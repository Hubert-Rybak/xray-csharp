using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text.Json;
using System.Xml.Linq;

sealed partial class Analyzer
{
    // Attach probes to a private overlay for a trusted test build. The original
    // checkout, project files and normal build pipeline are never rewritten.
    public void Instrument(string root, string output, byte[] snapshot, List<Node> nodes)
    {
        if (Directory.Exists(output) || File.Exists(output))
            throw new InvalidDataException("Choose a new, empty plan path. Existing paths are never replaced.");
        var plan = Path.GetFullPath(output);
        var relative = Path.GetRelativePath(root, plan);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar))
            throw new InvalidDataException("Choose a plan directory outside the source tree.");
        var overlay = Directory.CreateDirectory(Path.Combine(plan, "sources")).FullName;
        var assembly = typeof(Analyzer).Assembly;
        using var reader = new StreamReader(assembly.GetManifestResourceStream("Xray.Probe")!);
        File.WriteAllText(Path.Combine(plan, "Probe.g.cs"), reader.ReadToEnd().Replace("__PLAN_ID__", Observations.Token(snapshot)));
        File.WriteAllBytes(Path.Combine(plan, "snapshot.json"), snapshot);
        var inputs = new XElement("ItemGroup");
        var skipped = new SortedDictionary<int, string>();
        var count = 0;
        var files = 0;
        var items = nodes.Select((node, slot) => (node, slot))
            .Where(item =>
            {
                if (definitions.ContainsKey(item.node.Id)) return true;
                skipped[item.slot] = "This source dependency has no C# probe.";
                return false;
            }).Select(item => (item.node, item.slot, def: definitions[item.node.Id]));
        foreach (var group in items.GroupBy(item => item.def.Source.SyntaxTree))
        {
            var rewriter = new Probes();
            foreach (var (node, slot, def) in group)
            {
                if (def.Body == null)
                {
                    skipped[slot] = "No source body was available.";
                    continue;
                }
                var body = Scope(def)!;
                // Iterators may suspend between calls. Holding an async-local
                // frame across yield would associate the consumer with the iterator.
                if (body.DescendantNodesAndSelf(Traverse).Any(n => n is YieldStatementSyntax))
                {
                    skipped[slot] = "An iterator can suspend between calls. Its body has no probe.";
                    continue;
                }
                if (body is CompilationUnitSyntax) rewriter.Startup = slot;
                else if (body is BlockSyntax block) rewriter.Blocks[block.SpanStart] = slot;
                else if (body is ExpressionSyntax expr)
                {
                    var handler = def.Body as LambdaExpressionSyntax;
                    var method = handler == null ? def.Symbol : def.Model.GetSymbolInfo(handler).Symbol as IMethodSymbol;
                    if (method == null)
                    {
                        skipped[slot] = handler == null ? "The route uses a separate handler. Inspect its target method."
                            : "The compiler could not determine the lambda return type.";
                        continue;
                    }
                    if (expr is RefExpressionSyntax || method.ReturnsByRef || method.ReturnsByRefReadonly)
                    {
                        skipped[slot] = "A ref-return expression cannot use the generated method wrapper.";
                        continue;
                    }
                    bool effect = method.ReturnsVoid || method.IsAsync &&
                        method.ReturnType is INamedTypeSymbol { Arity: 0, Name: "Task" or "ValueTask" };
                    rewriter.Expressions[(handler ?? def.Source).SpanStart] = (slot, effect);
                }
                else
                {
                    skipped[slot] = "The source body does not support a probe.";
                    continue;
                }
                if (node.Entry.Length != 0) rewriter.Entries.Add(slot);
                if (node.Entry == "TEST") rewriter.Tests.Add(slot);
                foreach (var step in Flatten(node.Steps))
                    if (step.Decision is int decision) rewriter.Decisions[decision] = slot;
            }
            if (rewriter.Count == 0) continue;
            var file = Path.Combine(root, group.Key.FilePath);
            var generated = Path.Combine(overlay, $"{files++}.cs");
            var result = rewriter.Visit(group.Key.GetRoot())!;
            count += rewriter.Count;
            var source = $"#line 1 {SymbolDisplay.FormatLiteral(file, true)}\n" + result.ToFullString();
            // Reparse the serialized text. A valid syntax tree can still print
            // invalid C# when a rewrite moves trivia over a directive boundary.
            if (!group.Key.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                var overlayTree = CSharpSyntaxTree.ParseText(source, (CSharpParseOptions)group.Key.Options);
                var error = overlayTree.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
                if (error != null)
                    throw new InvalidDataException($"Probe overlay for {group.Key.FilePath} failed syntax validation ({error.Id}).");
            }
            File.WriteAllText(generated, source);
            inputs.Add(new XElement("_XraySource", new XAttribute("Include", Escape(file)),
                new XElement("Expected", Convert.ToHexString(group.Key.GetText().GetChecksum().AsSpan())),
                new XElement("Overlay", Escape(generated))));
        }
        // Match only the files that the project's own Compile list selected.
        // Generated, linked and unrelated sources keep their normal items.
        var targets = new XElement("Project",
            new XElement("Target", new XAttribute("Name", "XraySourceOverlay"),
                new XAttribute("BeforeTargets", "CoreCompile"),
                new XAttribute("Condition", "'$(MSBuildProjectExtension)' == '.csproj'"),
                inputs,
                new XElement("ItemGroup",
                    new XElement("_XraySkip", new XAttribute("Include", "@(_XraySource)")),
                    Remove("_XraySkip", "Compile"),
                    Remove("_XraySource", "_XraySkip")),
                // Do not silently substitute an old overlay after source edits.
                new XElement("GetFileHash", new XAttribute("Files", "@(_XraySource)"),
                    new XAttribute("Algorithm", "SHA256"),
                    new XElement("Output", new XAttribute("TaskParameter", "Items"), new XAttribute("ItemName", "_XrayHashed"))),
                new XElement("Error", new XAttribute("Condition", "'%(_XrayHashed.Expected)' != '%(_XrayHashed.FileHash)'"),
                    new XAttribute("Text", "Xray source changed since instrumentation. Regenerate the plan for %(_XrayHashed.Identity).")),
                new XElement("ItemGroup",
                    Remove("Compile", "_XraySource"),
                    new XElement("Compile", new XAttribute("Include", "@(_XraySource->'%(Overlay)')")),
                    new XElement("Compile", new XAttribute("Include", Escape(Path.Combine(plan, "Probe.g.cs"))),
                        new XAttribute("Condition", "'@(_XraySource)' != ''")))));
        File.WriteAllBytes(Path.Combine(plan, "skipped.json"), JsonSerializer.SerializeToUtf8Bytes(skipped));
        targets.Save(Path.Combine(plan, "Xray.targets"));
        Console.Error.WriteLine($"Prepared {count}/{definitions.Count} C# probes in {files} source overlays. No application code was run.");
    }

    static XElement Remove(string name, string items) => new(name,
        new XAttribute("Remove", $"@({items})"), new XAttribute("MatchOnMetadata", "FullPath"),
        new XAttribute("MatchOnMetadataOptions", "PathLike"));

    static string Escape(string value)
    {
        foreach (var c in "%$@();*?'") value = value.Replace(c.ToString(), $"%{(int)c:X2}");
        return value;
    }
}

sealed class Probes : CSharpSyntaxRewriter
{
    internal readonly HashSet<int> Entries = [];
    internal readonly HashSet<int> Tests = [];
    internal int? Startup;
    internal int Count => Blocks.Count + Expressions.Count + (Startup == null ? 0 : 1);
    internal readonly Dictionary<int, int> Blocks = [];
    internal readonly Dictionary<int, int> Decisions = [];
    internal readonly Dictionary<int, (int Slot, bool Effect)> Expressions = [];
    StatementSyntax Enter(int slot) => SyntaxFactory.ParseStatement(
        $"using var __xrayScope{slot} = global::Xray.Generated.Probe.Enter({slot},{(Entries.Contains(slot) ? "true" : "false")},{(Tests.Contains(slot) ? "true" : "false")});");

    public override SyntaxNode? VisitCompilationUnit(CompilationUnitSyntax node)
    {
        var unit = (CompilationUnitSyntax)base.VisitCompilationUnit(node)!;
        if (Startup is not int slot) return unit;
        var first = unit.Members.OfType<GlobalStatementSyntax>().First();
        var index = unit.Members.IndexOf(first);
        var probe = SyntaxFactory.GlobalStatement(Enter(slot)).WithLeadingTrivia(first.GetLeadingTrivia());
        return unit.WithMembers(unit.Members.Replace(first, first.WithoutLeadingTrivia()).Insert(index, probe));
    }

    public override SyntaxNode? VisitBlock(BlockSyntax node)
    {
        var block = (BlockSyntax)base.VisitBlock(node)!;
        return Blocks.TryGetValue(node.SpanStart, out var slot)
            ? block.WithStatements(block.Statements.Insert(0, Enter(slot))) : block;
    }

    public override SyntaxNode? VisitConditionalExpression(ConditionalExpressionSyntax node)
    {
        var expr = (ConditionalExpressionSyntax)base.VisitConditionalExpression(node)!;
        if (!Decisions.TryGetValue(node.SpanStart, out var slot)) return expr;
        var wrapper = SyntaxFactory.ParseExpression(
            $"global::Xray.Generated.Probe.Condition({slot},{node.SpanStart},({expr.Condition.WithoutTrivia()}))");
        return expr.WithCondition(wrapper.WithTriviaFrom(expr.Condition));
    }

    public override SyntaxNode? VisitIfStatement(IfStatementSyntax node)
    {
        var test = (IfStatementSyntax)base.VisitIfStatement(node)!;
        if (!Decisions.TryGetValue(node.SpanStart, out var slot)) return test;
        BlockSyntax Count(StatementSyntax? body, bool taken)
        {
            var hit = SyntaxFactory.ParseStatement(
                $"global::Xray.Generated.Probe.Branch({slot},{node.SpanStart},{(taken ? "true" : "false")});");
            if (body is BlockSyntax block) return block.WithStatements(block.Statements.Insert(0, hit));
            return body == null ? SyntaxFactory.Block(hit) : SyntaxFactory.Block(hit, body);
        }
        return test.WithStatement(Count(test.Statement, true))
            .WithElse(test.Else == null ? SyntaxFactory.ElseClause(Count(null, false))
                : test.Else.WithStatement(Count(test.Else.Statement, false)));
    }

    public override SyntaxNode? Visit(SyntaxNode? node)
    {
        var result = base.Visit(node);
        if (node == null || !Expressions.TryGetValue(node.SpanStart, out var frame)) return result;
        BlockSyntax Block(ExpressionSyntax expr)
        {
            var statement = SyntaxFactory.ParseStatement((frame.Effect || expr is ThrowExpressionSyntax
                ? "" : "return ") + expr.WithoutTrailingTrivia().ToFullString() + ";");
            return SyntaxFactory.Block(Enter(frame.Slot), statement);
        }
        BlockSyntax Body(ArrowExpressionClauseSyntax arrow, SyntaxToken semi) =>
            Block(arrow.Expression).WithTrailingTrivia(semi.TrailingTrivia);
        return result switch
        {
            ParenthesizedLambdaExpressionSyntax { ExpressionBody: { } e } lambda =>
                lambda.WithBody(Block(e).WithTrailingTrivia(e.GetTrailingTrivia())),
            SimpleLambdaExpressionSyntax { ExpressionBody: { } e } lambda =>
                lambda.WithBody(Block(e).WithTrailingTrivia(e.GetTrailingTrivia())),
            MethodDeclarationSyntax { ExpressionBody: { } e } m => m.WithBody(Body(e, m.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default),
            ConstructorDeclarationSyntax { ExpressionBody: { } e } c => c.WithBody(Body(e, c.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default),
            AccessorDeclarationSyntax { ExpressionBody: { } e } a => a.WithBody(Body(e, a.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default),
            LocalFunctionStatementSyntax { ExpressionBody: { } e } l => l.WithBody(Body(e, l.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default),
            // The semicolon ended the property, so its trailing comments and newline
            // belong after the accessor list, outside the generated getter.
            PropertyDeclarationSyntax { ExpressionBody: { } e } p => p.WithAccessorList(SyntaxFactory.AccessorList()
                .AddAccessors(SyntaxFactory.AccessorDeclaration(SyntaxKind.GetAccessorDeclaration)
                    .WithBody(Block(e.Expression)))
                .WithTrailingTrivia(p.SemicolonToken.TrailingTrivia)).WithExpressionBody(null).WithSemicolonToken(default),
            _ => result
        };
    }
}
