using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

sealed partial class Analyzer(Projects projects, SqlIndex sql)
{
    readonly Dictionary<string, Definition> definitions = new(StringComparer.Ordinal);
    readonly Dictionary<ISymbol, Definition> methods = new(SymbolEqualityComparer.Default);
    readonly HashSet<string> properties = new();
    public readonly HashSet<string> Warnings = projects.Warnings;

    static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    static string ShortName(ExpressionSyntax e) => e switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
        SimpleNameSyntax n => n.Identifier.ValueText,
        MemberBindingExpressionSyntax b => b.Name.Identifier.ValueText,
        _ => ""
    };
    static string Words(string name) =>
        Regex.Replace(name.Replace('_', ' '), "(?<=[a-z0-9])(?=[A-Z])", " ");
    static string? Literal(ExpressionSyntax? e) =>
        e is LiteralExpressionSyntax l && l.IsKind(SyntaxKind.StringLiteralExpression) ? l.Token.ValueText : null;
    static string Route(params string?[] parts) =>
        "/" + string.Join("/", parts.Select(s => s?.Trim('/')).Where(s => !string.IsNullOrEmpty(s)));
    static string Attr(AttributeSyntax a) => a.Name.ToString().Split('.').Last().Replace("Attribute", "");
    static Parameter[] Parameters(IEnumerable<ParameterSyntax> list) =>
        list.Select(p => new Parameter(p.Identifier.ValueText, p.Type?.ToString() ?? "var")).ToArray();

    void Register(Definition def)
    {
        if (definitions.ContainsKey(def.Id))
        {
            var key = $"{def.Id}@{def.Source.SyntaxTree.FilePath}";
            var suffix = 1;
            while (definitions.ContainsKey(key)) key = $"{def.Id}@{def.Source.SyntaxTree.FilePath}#{++suffix}";
            Warnings.Add($"Duplicate identity {def.Id}. Using {key}.");
            def = def with { Id = key };
        }
        definitions.Add(def.Id, def);
        if (def.Symbol is not { } symbol) return;
        methods[symbol.OriginalDefinition] = def;
    }

    public void Discover(SyntaxTree tree)
    {
        var model = projects.Model(tree);
        var root = tree.GetCompilationUnitRoot();
        foreach (var syntax in root.DescendantNodes())
        {
            switch (syntax)
            {
                case TypeDeclarationSyntax type when model.GetDeclaredSymbol(type) is INamedTypeSymbol definedType:
                    DiscoverContract(model, type, definedType);
                    IndexType(definedType, projects.Owner(tree));
                    break;
                case BaseMethodDeclarationSyntax m when m is MethodDeclarationSyntax or ConstructorDeclarationSyntax:
                    if (m.Body == null && m.ExpressionBody == null) break;
                    AddMethod(model, m, m.Body ?? m.ExpressionBody?.Expression as SyntaxNode,
                        m.ParameterList, model.GetDeclaredSymbol(m));
                    break;
                case PropertyDeclarationSyntax property when model.GetDeclaredSymbol(property) is IPropertySymbol prop:
                    if (property.Initializer != null) RecordInitializer(model, property, property.Initializer.Value);
                    if (property.ExpressionBody != null && prop.GetMethod != null)
                        AddAccessor(model, property, property.ExpressionBody.Expression, prop.GetMethod, prop.Name);
                    if (property.AccessorList == null) break;
                    foreach (var accessor in property.AccessorList.Accessors)
                    {
                        if (accessor.Body == null && accessor.ExpressionBody == null) continue;
                        if (model.GetDeclaredSymbol(accessor) is IMethodSymbol symbol)
                            AddAccessor(model, accessor, accessor.Body ?? accessor.ExpressionBody!.Expression as SyntaxNode,
                                symbol, prop.Name);
                    }
                    break;
                case LocalFunctionStatementSyntax local:
                    AddMethod(model, local, local.Body ?? local.ExpressionBody?.Expression as SyntaxNode,
                        local.ParameterList, model.GetDeclaredSymbol(local));
                    break;
                case InvocationExpressionSyntax call when ShortName(call.Expression) is
                    "MapGet" or "MapPost" or "MapPut" or "MapDelete" or "MapPatch" or "MapHead":
                    AddEndpoint(model, call);
                    break;
                case InvocationExpressionSyntax registration:
                    if (ShortName(registration.Expression) == "AddServiceEndpoint")
                        DiscoverEndpointRegistration(model, registration);
                    DiscoverRegistration(model, registration);
                    break;
                case AssignmentExpressionSyntax assignment:
                    if (assignment.IsKind(SyntaxKind.AddAssignmentExpression))
                        DiscoverEvent(model, assignment);
                    RecordInjection(model, assignment);
                    break;
                case VariableDeclaratorSyntax { Initializer: { } initializer } variable when variable.Parent?.Parent is FieldDeclarationSyntax:
                    RecordInitializer(model, variable, initializer.Value);
                    break;
            }
        }
        if (root.Members.OfType<GlobalStatementSyntax>().Any())
            Register(new($"startup:{tree.FilePath}", "MAIN", "Application startup", "Program", root, root,
                [], model, null));
    }

    void AddAccessor(SemanticModel model, SyntaxNode source, SyntaxNode body, IMethodSymbol method, string property)
    {
        properties.Add(property);
        var label = (method.MethodKind == MethodKind.PropertyGet ? "get " : "set ") + property;
        Register(new(method.GetDocumentationCommentId() ?? method.ToDisplayString(), "", label, method.ContainingType.Name,
            source, body, method.Parameters.Select(p => new Parameter(p.Name, p.Type.Name)).ToArray(), model, method));
    }

    static bool IsBackgroundJob(IMethodSymbol method)
    {
        if (method.IsStatic || method.Parameters.Length != 1 ||
            method.Parameters[0].Type.Name != "CancellationToken") return false;
        if (method.Name == "ExecuteAsync" && method.IsOverride)
            return Hierarchy(method.ContainingType.BaseType).Any(t =>
                t.ToDisplayString() == "Microsoft.Extensions.Hosting.BackgroundService");
        var name = method.ExplicitInterfaceImplementations.FirstOrDefault()?.Name ?? method.Name;
        return name == "StartAsync" && method.ContainingType.AllInterfaces.Any(t =>
            t.ToDisplayString() == "Microsoft.Extensions.Hosting.IHostedService");
    }

    void AddMethod(SemanticModel model, SyntaxNode source, SyntaxNode? body, ParameterListSyntax list, IMethodSymbol? symbol)
    {
        if (symbol == null || body == null) return;
        var owner = symbol.ContainingType.Name;
        var label = symbol.MethodKind == MethodKind.Constructor ? owner : symbol.Name;
        var entry = "";
        if (source is MethodDeclarationSyntax method)
        {
            var attrs = method.AttributeLists.SelectMany(l => l.Attributes).ToList();
            var http = attrs.FirstOrDefault(a => Attr(a) is "HttpGet" or "HttpPut" or "HttpPost"
                or "HttpDelete" or "HttpPatch" or "HttpHead" or "HttpOptions");
            if (http != null)
            {
                entry = Attr(http)[4..].ToUpperInvariant();
                var prefix = (method.Parent as TypeDeclarationSyntax)?.AttributeLists
                    .SelectMany(l => l.Attributes).FirstOrDefault(a => Attr(a) == "Route");
                string? Template(AttributeSyntax? a) => TextValue(model, a?.ArgumentList?.Arguments.FirstOrDefault()?.Expression);
                var path = Template(http) ?? Template(attrs.FirstOrDefault(a => Attr(a) == "Route"));
                label = (path?.StartsWith('/') == true || path?.StartsWith("~/") == true
                    ? Route(path.TrimStart('~')) : Route(Template(prefix), path))
                    .Replace("[controller]", Regex.Replace(owner, "Controller$", ""), StringComparison.OrdinalIgnoreCase)
                    .Replace("[action]", symbol.Name, StringComparison.OrdinalIgnoreCase);
                if (attrs.Count(a => Attr(a).StartsWith("Http")) > 1)
                    Warnings.Add($"{owner}.{symbol.Name}: showing only the first HTTP verb.");
            }
            else if (symbol.Name == "Main" && symbol.IsStatic) entry = "MAIN";
            else if (IsBackgroundJob(symbol)) entry = "JOB";
            else if (attrs.Any(a => Attr(a) is "Fact" or "Theory" or "Test" or "TestCase" or "TestMethod" or "DataTestMethod"))
                entry = "TEST";
            else if (attrs.Any(a => Attr(a) is "RelayCommand" or "Command") ||
                     (symbol.Name == "Execute" && symbol.ContainingType.AllInterfaces.Any(i => i.Name == "ICommand")))
                entry = "CMD";
            else if ((symbol.Parameters.LastOrDefault()?.Type.Name.EndsWith("EventArgs") == true &&
                      IsDesktopEvent(symbol)) ||
                     Regex.IsMatch(label, @"_(Click|Tapped|Loaded|Changed|KeyDown|Submit)$"))
                entry = "UI";
        }
        if (entry is "UI" or "CMD") label = Words(label);
        if (entry == "TEST") projects.MarkTest(source.SyntaxTree);
        if (entry is "TEST" or "JOB") label = owner + "." + label;
        var id = symbol.MethodKind == MethodKind.LocalFunction
            ? $"{symbol.ContainingSymbol.ToDisplayString()}::{symbol.ToDisplayString()}@{source.SyntaxTree.FilePath}"
            : symbol.GetDocumentationCommentId() ?? symbol.ToDisplayString();
        Register(new(id, entry, label, owner, source, body, Parameters(list.Parameters), model, symbol));
    }

    void AddEndpoint(SemanticModel model, InvocationExpressionSyntax call)
    {
        var args = call.ArgumentList.Arguments;
        if (args.Count < 2) return;
        var verb = ShortName(call.Expression)[3..].ToUpperInvariant();
        var pattern = args[0].Expression;
        var path = TextValue(model, pattern);
        if (path == null)
        {
            Warnings.Add($"{call.SyntaxTree.FilePath}:{Line(call)} dynamic route.");
            path = pattern.ToString();
        }
        if (call.Expression is MemberAccessExpressionSyntax member)
            path = GroupedRoute(model, member.Expression, path);
        var handler = args[^1].Expression;
        var parameters = handler switch
        {
            ParenthesizedLambdaExpressionSyntax p => Parameters(p.ParameterList.Parameters),
            SimpleLambdaExpressionSyntax s => Parameters([s.Parameter]),
            _ => Array.Empty<Parameter>()
        };
        var id = $"endpoint:{verb}:{path}";
        // Separate test hosts can intentionally reuse the very same URL.
        // Give each test's endpoint an identity stable under line movement.
        if (call.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault() is { } enclosing &&
            model.GetDeclaredSymbol(enclosing) is { } method && methods.TryGetValue(method, out var host) &&
            host.Entry == "TEST") id += "@" + host.Id;
        Register(new(id, verb, path, "Minimal API", call, handler, parameters, model, null));
    }

    public List<Node> Analyze()
    {
        IndexRegistrations();
        BindServiceOperations();
        BindEvents();
        BindCallbacks();
        IndexConstructions();
        bool TestEntry(Definition def) => def.Entry == "TEST" ||
            def.Entry.Length != 0 && projects.IsVerification(def.Source.SyntaxTree);
        var items = definitions.Values.OrderBy(TestEntry).ToArray();
        var result = new Node[items.Length];
        Parallel.For(0, items.Length, i =>
        {
            var def = items[i];
            var parameters = def.Parameters;
            Step[] steps;
            if (def.Owner == "Minimal API" && def.Body is ExpressionSyntax handler && handler is not LambdaExpressionSyntax)
            {
                var resolution = Resolve(def.Model, handler);
                var target = resolution.Target;
                if (target != null) parameters = target.Parameters;
                else lock (Warnings) Warnings.Add($"Unresolved handler for {def.Label}");
                steps = [new("call", handler.ToString(), Line(handler), target?.Id, Binding: resolution.Reason, Choices: resolution.Choices, Contract: resolution.Contract)];
            }
            else
            {
                var body = Scope(def)!;
                if (body is ExpressionSyntax expr && def.Symbol?.ReturnsVoid == true)
                {
                    steps = Effect(def.Model, expr).ToArray();
                }
                else steps = Describe(def.Model, body).ToArray();
            }
            var allSteps = Flatten(steps).ToArray();
            var targets = allSteps.SelectMany(s => s.Choices?.Select(c => c.Target) ??
                (s.Target is null ? [] : new[] { s.Target })).Distinct().ToArray();
            var source = def.Source;
            var code = source.ToString();
            if (source is CompilationUnitSyntax unit)
                code = unit.SyntaxTree.GetText().ToString(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
                    unit.Members.OfType<GlobalStatementSyntax>().First().SpanStart,
                    unit.Members.OfType<GlobalStatementSyntax>().Last().Span.End));
            var tokens = source is CompilationUnitSyntax top
                ? top.Members.OfType<GlobalStatementSyntax>().SelectMany(g => g.DescendantTokens())
                : source.DescendantTokens();
            // Token boundaries matter ("a + +b" vs "a++ + b"). Trivia and line shifts do not.
            var normalized = string.Join('\0', tokens.Select(t => t.Text));
            // Registration-only changes affect callers too. Exclude source
            // locations, comments and measured counts from semantic identity.
            var links = allSteps.Select(s => s.Callback is { } callback ?
                $"{s.Target}|{callback.Via}|{callback.Parameter}|{callback.Conditional}|{callback.Guard}" :
                s.Choices == null ? s.Target : DispatchIdentity(s));
            var exposures = operations.GetValueOrDefault(def.Id);
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                def.Label + "\0" + normalized + "\0" + string.Join('\0', links) + ExposureIdentity(exposures))));
            var first = source is CompilationUnitSyntax cu ? (SyntaxNode)cu.Members.OfType<GlobalStatementSyntax>().First() : source;
            result[i] = new(def.Id, fingerprint, def.Entry, def.Label, def.Owner, source.SyntaxTree.FilePath,
                Line(first), code, parameters, steps, targets, def.Entry == "" ? null : def.Symbol?.Name, projects.Owner(source.SyntaxTree))
                { Exposures = exposures };
            if (TestEntry(def)) result[i] = result[i] with { EntryGroup = "Tests" };
        });
        return result.Concat(sql.Nodes()).ToList();
    }

    string DispatchIdentity(Step step) => System.Text.Json.JsonSerializer.Serialize(new
    {
        step.Contract,
        Candidates = step.Choices!.Select(c => new
        {
            c.Target,
            c.Binding,
            Origins = c.Origins?.Select(o => new { o.Implementation, o.Via, o.Guard, o.Components }),
            Registrations = (c.Registrations ?? c.RegistrationRefs?.Select(i => records[i].Declaration))?.Select(r => new
            {
                r.Service,
                r.Implementation,
                r.Lifetime,
                r.Key,
                r.Conditional,
                r.Guard,
                r.OpenGeneric,
                r.Order
            })
        })
    });

    static IEnumerable<Step> Flatten(IEnumerable<Step> steps)
    {
        foreach (var step in steps)
        {
            yield return step;
            if (step.Yes != null) foreach (var child in Flatten(step.Yes)) yield return child;
            if (step.No != null) foreach (var child in Flatten(step.No)) yield return child;
        }
    }
}
