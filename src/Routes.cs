using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Globalization;
using System.Text;

sealed partial class Analyzer
{
    // Reject a mutable alias rather than reporting its initial value as a fact.
    static ExpressionSyntax? LocalValue(SemanticModel model, IdentifierNameSyntax name)
    {
        if (model.GetSymbolInfo(name).Symbol is not ILocalSymbol local ||
            local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not VariableDeclaratorSyntax
            { Initializer.Value: { } value } declaration || declaration.SyntaxTree != model.SyntaxTree ||
            value.Span.End > name.SpanStart) return null;
        var scope = declaration.Ancestors().FirstOrDefault(n => n is BlockSyntax or CompilationUnitSyntax);
        if (scope == null) return null;
        foreach (var use in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (use.Identifier.ValueText != local.Name || use.SpanStart < declaration.Span.End) continue;
            if (use.Parent is AssignmentExpressionSyntax a && a.Left == use ||
                use.Parent is ArgumentSyntax arg && arg.RefKindKeyword.Kind() is SyntaxKind.OutKeyword or SyntaxKind.RefKeyword ||
                use.Parent is PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax &&
                    use.Parent.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                        or SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression)
                return null;
        }
        return value;
    }

    // Only fold syntax with known values. Do not evaluate user expressions,
    // execute ToString on application objects, or read configuration.
    static string? TextValue(SemanticModel model, ExpressionSyntax? expr, int depth = 0)
    {
        if (expr == null || depth > 12) return null;
        expr = Unwrap(expr);
        if (Literal(expr) is { } text) return text;
        if (model.GetConstantValue(expr) is { HasValue: true, Value: { } constant })
            return Convert.ToString(constant, CultureInfo.InvariantCulture);
        string? Read(ExpressionSyntax? e) => TextValue(model, e, depth + 1);
        if (expr is IdentifierNameSyntax id) return Read(LocalValue(model, id));
        if (expr is BinaryExpressionSyntax concat && concat.IsKind(SyntaxKind.AddExpression) &&
            model.GetTypeInfo(concat).Type?.SpecialType == SpecialType.System_String &&
            Read(concat.Left) is { } left && Read(concat.Right) is { } right && left.Length + right.Length < 65536)
            return left + right;
        if (expr is not InterpolatedStringExpressionSyntax interpolation) return null;
        var result = new StringBuilder();
        var raw = interpolation.StringStartToken.Text.Contains("\"\"\"", StringComparison.Ordinal);
        foreach (var part in interpolation.Contents)
        {
            if (part is InterpolatedStringTextSyntax literal)
            {
                var chunk = literal.TextToken.ValueText;
                result.Append(raw ? chunk : chunk.Replace("{{", "{").Replace("}}", "}"));
            }
            else if (part is InterpolationSyntax { AlignmentClause: null, FormatClause: null } p &&
                     Read(p.Expression) is { } field) result.Append(field);
            else return null;
            if (result.Length > 65536) return null;
        }
        return result.ToString();
    }

    string GroupedRoute(SemanticModel model, ExpressionSyntax receiver, string path)
    {
        for (int i = 0; i < 32; i++)
        {
            receiver = Unwrap(receiver);
            if (receiver is IdentifierNameSyntax variable && LocalValue(model, variable) is { } value)
            {
                receiver = value;
                continue;
            }
            if (receiver is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax builder } call)
                break;
            // Keep following fluent metadata calls such as WithTags, HasApiVersion
            // and RequireAuthorization. Only MapGroup contributes a route segment.
            if (builder.Name.Identifier.ValueText == "MapGroup")
            {
                var segment = TextValue(model, call.ArgumentList.Arguments.FirstOrDefault()?.Expression);
                if (segment == null)
                    Warnings.Add($"{call.SyntaxTree.FilePath}:{Line(call)} dynamic route group. Prefix is approximate.");
                path = Route(segment ?? "{group}", path);
            }
            receiver = builder.Expression;
        }
        return path;
    }

    readonly Dictionary<ISymbol, string> eventEntries = new(SymbolEqualityComparer.Default);

    static bool IsDesktopEvent(IMethodSymbol method) =>
        Hierarchy(method.ContainingType).Any(t => t.Name is "Window" or "Form" or "Page" or "UserControl" or "Control" ||
            t.ContainingNamespace.ToDisplayString().StartsWith("System.Windows.", StringComparison.Ordinal)) ||
        method.Parameters.Any(p => p.Type.ContainingNamespace?.ToDisplayString().StartsWith(
            "System.Windows", StringComparison.Ordinal) == true);

    void DiscoverEvent(SemanticModel model, AssignmentExpressionSyntax add)
    {
        if (add.Left is not MemberAccessExpressionSyntax e ||
            e.Name.Identifier.ValueText is not ("Elapsed" or "Tick" or "Click" or "Tapped" or "Loaded" or "KeyDown" or "Submit"))
            return;
        var handler = model.GetSymbolInfo(add.Right).Symbol as IMethodSymbol;
        if (handler == null) return;
        var timer = model.GetTypeInfo(e.Expression).Type?.Name.EndsWith("Timer", StringComparison.Ordinal) == true;
        eventEntries[handler.OriginalDefinition] = timer && e.Name.Identifier.ValueText is "Elapsed" or "Tick" ? "JOB" : "UI";
    }

    void BindEvents()
    {
        foreach (var (symbol, entry) in eventEntries)
            if (methods.TryGetValue(symbol, out var method) && definitions[method.Id].Entry is "" or "UI")
                ReplaceDefinition(method with
                {
                    Entry = entry,
                    Label = entry == "JOB"
                    ? method.Owner + "." + method.Symbol!.Name : Words(method.Symbol!.Name)
                });
    }
}
