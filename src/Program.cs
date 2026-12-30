using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

if (args is ["observe", var plan, var traces, var destination])
{
    try
    {
        Observations.Merge(plan, traces, destination);
        return 0;
    }
    catch (Exception error) when (error is JsonException or IOException or InvalidOperationException or
        KeyNotFoundException or InvalidDataException or FormatException or OverflowException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Cannot import trace: {error.Message}");
        return 1;
    }
}

bool instrument = args.Length >= 3 && args[0] == "instrument";
if (instrument) args = args[1..];
if (args.Length is < 2 or > 3 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: xray-csharp SOURCE_DIR OUTPUT.json [DISPLAY_NAME]");
    Console.Error.WriteLine("       xray-provider-csharp instrument SOURCE_DIR NEW_PLAN_DIR [DISPLAY_NAME]");
    Console.Error.WriteLine("       xray-provider-csharp observe PLAN_DIR TRACE_DIR OUTPUT.json");
    return 2;
}

var clock = System.Diagnostics.Stopwatch.StartNew();
void Profile(string stage)
{
    if (Environment.GetEnvironmentVariable("XRAY_TIMINGS") == "1")
        Console.Error.WriteLine($"{stage}: {clock.ElapsedMilliseconds} ms");
    clock.Restart();
}
var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[0]));
var files = Sources(root).Order(StringComparer.Ordinal).ToArray();
var paths = files.Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
var scripts = files.Where(p => p.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)).ToArray();
if (paths.Length == 0 && (scripts.Length == 0 || instrument))
{
    Console.Error.WriteLine(instrument ? "Instrumentation requires C# source." : "No C# or SQL source files found.");
    return 1;
}
var trees = new SyntaxTree[paths.Length];
Parallel.For(0, paths.Length, i =>
{
    var file = Path.GetRelativePath(root, paths[i]).Replace(Path.DirectorySeparatorChar, '/');
    using var stream = File.OpenRead(paths[i]);
    trees[i] = CSharpSyntaxTree.ParseText(SourceText.From(stream, checksumAlgorithm: SourceHashAlgorithm.Sha256), path: file);
});

Profile("parse");
var projects = new Projects(root, trees, files.Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToArray(), scripts);
var sql = new SqlIndex(root, scripts, projects);
var analyzer = new Analyzer(projects, sql);
foreach (var tree in trees)
{
    var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
    if (errors.Count > 0) analyzer.Warnings.Add($"{tree.FilePath}: {errors.Count} syntax errors. First: {errors[0]}");
    analyzer.Discover(tree);
}
Profile("discover");
var nodes = analyzer.Analyze();
Profile("analyze");
var report = new
{
    version = 1,
    provider = "csharp",
    language = "C#",
    name = args.Length == 3 ? args[2] : new DirectoryInfo(root).Name,
    files = paths.Length + scripts.Length,
    sourceKinds = new[] { new { label = "C#", files = paths.Length }, new { label = "SQL", files = scripts.Length } }
        .Where(k => k.files > 0),
    projects = projects.Items,
    registrations = analyzer.Registrations,
    warnings = analyzer.Warnings.Order(StringComparer.Ordinal),
    nodes
};
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    MaxDepth = 256,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
};
if (instrument)
{
    try
    {
        analyzer.Instrument(root, args[1], JsonSerializer.SerializeToUtf8Bytes(report, options), nodes);
    }
    catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}
else
{
    using var output = File.Create(args[1]);
    JsonSerializer.Serialize(output, report, options);
}
Profile("serialize");
Console.Error.WriteLine($"{paths.Length + scripts.Length} files, {nodes.Count} symbols, {nodes.Count(n => n.Entry != "")} entry points, {analyzer.Warnings.Count} warnings");
return 0;

static IEnumerable<string> Sources(string directory)
{
    foreach (var path in Directory.EnumerateFileSystemEntries(directory))
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith('.') || name is "bin" or "obj" or "node_modules" or "packages") continue;
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
        if (attributes.HasFlag(FileAttributes.Directory))
        {
            foreach (var nested in Sources(path)) yield return nested;
        }
        else if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                 name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ||
                 (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".g.cs")))
            yield return path;
    }
}
