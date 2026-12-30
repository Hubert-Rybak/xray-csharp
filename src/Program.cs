using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text.Json;
using System.Text.Json.Serialization;

if (args.Length is < 2 or > 3 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: xray-csharp SOURCE_DIR OUTPUT.json [DISPLAY_NAME]");
    return 2;
}

var clock = System.Diagnostics.Stopwatch.StartNew();
void Profile(string stage)
{
    if (Environment.GetEnvironmentVariable("XRAY_TIMINGS") == "1")
        Console.Error.WriteLine($"{stage}: {clock.ElapsedMilliseconds} ms");
    clock.Restart();
}
var root = Path.GetFullPath(args[0]);
var paths = Sources(root).Order(StringComparer.Ordinal).ToArray();
if (paths.Length == 0)
{
    Console.Error.WriteLine("No C# source files found.");
    return 1;
}
var trees = new SyntaxTree[paths.Length];
Parallel.For(0, paths.Length, i =>
{
    var file = Path.GetRelativePath(root, paths[i]).Replace(Path.DirectorySeparatorChar, '/');
    trees[i] = CSharpSyntaxTree.ParseText(File.ReadAllText(paths[i]), path: file);
});

Profile("parse");
// Supply common SDK implicit usings for symbol binding in source-only scans.
var globals = CSharpSyntaxTree.ParseText("""
    global using System;
    global using System.Collections.Generic;
    global using System.Linq;
    global using System.Threading;
    global using System.Threading.Tasks;
    """);
var libraries = new[] { typeof(object), typeof(Enumerable), typeof(Console), typeof(System.Net.Http.HttpClient) }
    .Select(t => t.Assembly.Location).Append(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll"));
var compilation = CSharpCompilation.Create("Scan", trees.Append(globals),
    libraries.Distinct().Select(p => MetadataReference.CreateFromFile(p)),
    new CSharpCompilationOptions(OutputKind.ConsoleApplication));
var analyzer = new Analyzer(compilation);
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
    files = paths.Length,
    warnings = analyzer.Warnings.Order(StringComparer.Ordinal),
    nodes
};
using var output = File.Create(args[1]);
JsonSerializer.Serialize(output, report, new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    MaxDepth = 256,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
});
Profile("serialize");
Console.Error.WriteLine($"{paths.Length} files, {nodes.Count} symbols, {nodes.Count(n => n.Entry != "")} entry points, {analyzer.Warnings.Count} warnings");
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
        else if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".g.cs"))
            yield return path;
    }
}
