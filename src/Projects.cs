using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Xml;
using System.Xml.Linq;

record ProjectInfo(string Id, string Name, int Files, string[] References);

// Read a conservative subset of SDK project metadata. Never invoke MSBuild,
// evaluate imports or load project-supplied analyzers during a source scan.
sealed class Projects
{
    readonly Dictionary<string, string> owners = new(StringComparer.Ordinal);
    readonly Dictionary<string, CSharpCompilation> compilations = new(StringComparer.Ordinal);
    readonly Dictionary<string, HashSet<string>> dependents = new(StringComparer.Ordinal);
    readonly HashSet<string> verificationProjects = new(StringComparer.Ordinal);
    readonly HashSet<string> explicitProduction = new(StringComparer.Ordinal);
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string Caller, string Candidate), bool> visibility = new();

    // Projects are potential collaborators if at least one project can see
    // both (including a host referencing an application and its adapters).
    public bool Together(string? left, string? right) => left == right ||
        (left != null && right != null && dependents[left].Overlaps(dependents[right]));

    // Test and benchmark hosts can see the application. Their mocks and
    // references to otherwise separate hosts must not rewire the application.
    public bool CanSupply(string? caller, string? candidate)
    {
        if (caller == candidate) return true;
        if (caller == null || candidate == null) return false;
        return visibility.GetOrAdd((caller, candidate), pair =>
            verificationProjects.Contains(pair.Caller) ? Together(pair.Caller, pair.Candidate) :
            !verificationProjects.Contains(pair.Candidate) && dependents[pair.Caller].Any(id =>
                !verificationProjects.Contains(id) && dependents[pair.Candidate].Contains(id)));
    }

    // Called during discovery, before any dispatch queries.
    public void MarkTest(SyntaxTree source)
    {
        if (Owner(source) is { } id && !explicitProduction.Contains(id)) verificationProjects.Add(id);
    }

    public readonly List<ProjectInfo> Items = [];
    public readonly HashSet<string> Warnings = [];
    public bool IsVerification(SyntaxTree tree) => Owner(tree) is { } id && verificationProjects.Contains(id);
    public string? Owner(string file) => owners[file] is "" ? null : owners[file];
    public string? Owner(SyntaxTree tree) => Owner(tree.FilePath);
    public SemanticModel Model(SyntaxTree tree) => compilations[owners[tree.FilePath]].GetSemanticModel(tree);

    public Projects(string root, SyntaxTree[] trees, string[] projectFiles, string[] scripts)
    {
        string Relative(string path) => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
        var available = projectFiles.ToDictionary(Relative);
        var directories = projectFiles.GroupBy(f => Path.GetDirectoryName(f)!)
            .ToDictionary(g => g.Key, g => g.Select(Relative).ToArray());
        var web = new HashSet<string>();
        var graph = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (id, path) in available)
        {
            var links = new HashSet<string>();
            try
            {
                using var reader = XmlReader.Create(path, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 4_000_000
                });
                var xml = XDocument.Load(reader);
                bool Uses(string package) => xml.Descendants().Any(e => e.Name.LocalName == "PackageReference" &&
                    string.Equals(e.Attribute("Include")?.Value, package, StringComparison.OrdinalIgnoreCase));
                var testSetting = xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "IsTestProject")?.Value.Trim();
                if (bool.TryParse(testSetting, out var isTest))
                {
                    if (isTest) verificationProjects.Add(id);
                    else explicitProduction.Add(id);
                }
                // Standalone test hosts and fixture libraries often have no
                // test SDK or test methods. Check whole relative directory
                // segments so a checkout in /tmp/tests still scans normally.
                else if (Uses("Microsoft.NET.Test.Sdk") || Uses("BenchmarkDotNet") ||
                    id.Split('/').Any(s => s.Equals("tests", StringComparison.OrdinalIgnoreCase) ||
                        s.Equals("test", StringComparison.OrdinalIgnoreCase)))
                    verificationProjects.Add(id);
                if (xml.Root?.Attribute("Sdk")?.Value.Contains("Sdk.Web", StringComparison.OrdinalIgnoreCase) == true)
                    web.Add(id);
                foreach (var item in xml.Descendants().Where(x => x.Name.LocalName == "ProjectReference"))
                {
                    var value = item.Attribute("Include")?.Value;
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    var target = Relative(Path.GetFullPath(value.Replace('\\', '/'), Path.GetDirectoryName(path)!));
                    if (available.ContainsKey(target)) links.Add(target);
                    else Warnings.Add($"{id}: project reference outside the scan or requiring build evaluation.");
                }
            }
            catch (Exception ex) when (ex is XmlException or ArgumentException or IOException)
            {
                Warnings.Add($"{id}: cannot read project metadata, references may be incomplete.");
            }
            graph[id] = links.Order(StringComparer.Ordinal).ToArray();
        }
        foreach (var file in trees.Select(t => t.FilePath).Concat(scripts.Select(Relative)))
        {
            var folder = Path.GetDirectoryName(Path.Combine(root, file));
            var id = "";
            while (folder != null)
            {
                if (directories.TryGetValue(folder, out var projects))
                {
                    id = projects[0];
                    if (projects.Length > 1) Warnings.Add($"{id}: several projects share a directory. Using the first.");
                    break;
                }
                if (folder == root) break;
                folder = Path.GetDirectoryName(folder);
            }
            owners[file] = id;
        }
        var counts = owners.Values.CountBy(id => id).ToDictionary();
        var groups = trees.GroupBy(t => owners[t.FilePath]).ToDictionary(g => g.Key, g => g.ToArray());
        if (groups.ContainsKey("")) graph[""] = [];
        foreach (var id in graph.Keys) dependents[id] = [id];
        var references = StandardReferences().ToArray();
        var pending = new HashSet<string>();
        CSharpCompilation Compile(string id)
        {
            if (compilations.TryGetValue(id, out var existing)) return existing;
            pending.Add(id);
            var dependencies = new Dictionary<string, MetadataReference>();
            void AddReferences(string project)
            {
                foreach (var target in graph[project])
                {
                    if (pending.Contains(target))
                    {
                        Warnings.Add($"{project}: skipped cyclic project reference to {target}.");
                        continue;
                    }
                    if (dependencies.ContainsKey(target)) continue;
                    dependencies[target] = Compile(target).ToMetadataReference();
                    AddReferences(target);
                }
            }
            AddReferences(id);
            foreach (var dependency in dependencies.Keys) dependents[dependency].Add(id);
            const string common = """
                global using System;
                global using System.Collections.Generic;
                global using System.Linq;
                global using System.Threading;
                global using System.Threading.Tasks;
                """;
            const string aspnet = """
                global using Microsoft.AspNetCore.Builder;
                global using Microsoft.AspNetCore.Http;
                global using Microsoft.Extensions.DependencyInjection;
                global using Microsoft.Extensions.Hosting;
                """;
            var globals = CSharpSyntaxTree.ParseText(common + "\n" + (web.Contains(id) ? aspnet : ""));
            var sources = groups.GetValueOrDefault(id) ?? [];
            var assembly = id == "" ? "LooseFiles" : "Project_" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(id));
            var compilation = CSharpCompilation.Create(assembly, sources.Append(globals),
                references.Concat(dependencies.Values), new CSharpCompilationOptions(
                    sources.Any(t => t.GetCompilationUnitRoot().Members.Any(m => m.IsKind(SyntaxKind.GlobalStatement)))
                        ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary));
            pending.Remove(id);
            compilations[id] = compilation;
            return compilation;
        }
        foreach (var id in graph.Keys.Order(StringComparer.Ordinal))
        {
            Compile(id);
            if (id != "") Items.Add(new(id, Path.GetFileNameWithoutExtension(id),
                counts.GetValueOrDefault(id), graph[id]));
        }
    }

    static IEnumerable<MetadataReference> StandardReferences()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "framework-refs");
        if (Directory.Exists(bundled))
        {
            foreach (var path in Directory.EnumerateFiles(bundled, "*.dll").Order(StringComparer.Ordinal))
                yield return MetadataReference.CreateFromFile(path);
            yield break;
        }

        var runtime = new DirectoryInfo(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        // SDK reference assemblies are smaller than runtime implementations
        // and expose the compiler surface. Also support runtime-only installs.
        var shared = runtime.Parent!.Parent!;
        var packs = Path.Combine(shared.Parent!.FullName, "packs");
        var target = $"net{Environment.Version.Major}.{Environment.Version.Minor}";
        string Pack(string id) => Path.Combine(packs, id + ".Ref", runtime.Name, "ref", target);
        var core = Pack("Microsoft.NETCore.App");
        var asp = Pack("Microsoft.AspNetCore.App");
        if (!Directory.Exists(asp)) asp = Path.Combine(shared.FullName, "Microsoft.AspNetCore.App", runtime.Name);
        var paths = Directory.Exists(core) ? Directory.EnumerateFiles(core, "*.dll") :
            runtime.EnumerateFiles("*.dll").Select(f => f.FullName)
                .Where(p => Path.GetFileName(p).StartsWith("System.") || Path.GetFileName(p) is "mscorlib.dll" or "netstandard.dll");
        if (Directory.Exists(asp))
            paths = paths.Concat(Directory.EnumerateFiles(asp, "Microsoft.*.dll"));
        foreach (var path in paths.Order(StringComparer.Ordinal))
            yield return MetadataReference.CreateFromFile(path);
    }
}
