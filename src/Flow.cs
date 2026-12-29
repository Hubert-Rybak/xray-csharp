using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

sealed partial class Analyzer
{
    (Definition? Target, string? Binding) Resolve(SemanticModel model, ExpressionSyntax expression)
    {
        var info = model.GetSymbolInfo(expression);
        if (info.Symbol is IPropertySymbol prop)
        {
            var assignment = expression.Parent as AssignmentExpressionSyntax;
            var accessor = assignment?.Left == expression ? prop.SetMethod : prop.GetMethod;
            if (accessor != null && methods.TryGetValue(accessor.OriginalDefinition, out var property))
                return (property, "symbol");
        }
        if (info.Symbol is IMethodSymbol symbol)
        {
            var key = (symbol.ReducedFrom ?? symbol).OriginalDefinition;
            if (methods.TryGetValue(key, out var direct)) return (direct, "symbol");
            if (key.ContainingType?.TypeKind == TypeKind.Interface)
            {
                lock (implementations)
                {
                    if (!implementations.TryGetValue(key, out var implementation))
                    {
                        var candidates = byName.GetValueOrDefault(key.Name) ?? [];
                        var matches = candidates.Where(d => SymbolEqualityComparer.Default.Equals(
                            d.Symbol!.ContainingType.FindImplementationForInterfaceMember(key), d.Symbol)).ToArray();
                        implementation = matches.Length == 1 ? matches[0] : null;
                        implementations[key] = implementation;
                        if (matches.Length > 1) lock (Warnings) Warnings.Add($"Multiple implementations of {key}. Dispatch left unresolved.");
                    }
                    if (implementation != null) return (implementation, "possible implementation");
                }
            }
            return (null, null);
        }
        // A method group on an unresolved ASP.NET builder has no delegate type.
        var candidatesInSource = info.CandidateSymbols.OfType<IMethodSymbol>()
            .Select(s => methods.GetValueOrDefault(s.OriginalDefinition)).OfType<Definition>().Distinct().ToList();
        if (candidatesInSource.Count == 1) return (candidatesInSource[0], "candidate");
        return (null, null);
    }

    // Only export a closed set of expressions. The viewer never evaluates source text.
    static object? Value(ExpressionSyntax? e) => e switch
    {
        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.NullLiteralExpression) => new { literal = true, isNull = true },
        LiteralExpressionSyntax l => new { literal = true, value = l.Token.Value },
        InvocationExpressionSyntax call => new { result = call.Span.End },
        IdentifierNameSyntax id => new { path = id.Identifier.ValueText },
        MemberAccessExpressionSyntax m when m.DescendantNodes().All(n => n is IdentifierNameSyntax or MemberAccessExpressionSyntax)
            => new { path = m.ToString() },
        ParenthesizedExpressionSyntax p => Value(p.Expression),
        PrefixUnaryExpressionSyntax p when p.OperatorToken.Text is "!" or "-" =>
            new { op = p.OperatorToken.Text, right = Value(p.Operand) },
        BinaryExpressionSyntax b when b.OperatorToken.Text is
            "==" or "!=" or ">=" or "<=" or ">" or "<" or "&&" or "||" or "+" or "-" or "*" =>
            new { op = b.OperatorToken.Text, left = Value(b.Left), right = Value(b.Right) },
        IsPatternExpressionSyntax { Pattern: ConstantPatternSyntax c } p =>
            new { op = "==", left = Value(p.Expression), right = Value(c.Expression) },
        _ => null
    };

    static bool Traverse(SyntaxNode n) =>
        n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or TypeDeclarationSyntax);

    bool IsPropertyReference(ExpressionSyntax e) => properties.Count > 0 && e switch
    {
        MemberAccessExpressionSyntax member => properties.Contains(member.Name.Identifier.ValueText),
        IdentifierNameSyntax id when id.Parent is not MemberAccessExpressionSyntax => properties.Contains(id.Identifier.ValueText),
        _ => false
    };

    IEnumerable<Step> Calls(SemanticModel model, SyntaxNode source)
    {
        var expressions = source.DescendantNodesAndSelf(Traverse)
            .OfType<ExpressionSyntax>().Where(x => x is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax || IsPropertyReference(x))
            .OrderBy(x => x.Span.End);
        foreach (var e in expressions)
        {
            var (target, binding) = Resolve(model, e);
            if (target == null && e is not InvocationExpressionSyntax) continue;
            var arguments = (e as InvocationExpressionSyntax)?.ArgumentList ?? (e as BaseObjectCreationExpressionSyntax)?.ArgumentList;
            Dictionary<string, object?>? values = null;
            if (target != null && arguments != null)
            {
                values = new();
                var offset = 0;
                if (e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } &&
                    model.GetSymbolInfo(e).Symbol is IMethodSymbol { ReducedFrom: not null } && target.Parameters.Length > 0)
                {
                    values[target.Parameters[0].Name] = Value(access.Expression);
                    offset++;
                }
                for (int i = 0; i < arguments.Arguments.Count; i++)
                {
                    var arg = arguments.Arguments[i];
                    var name = arg.NameColon?.Name.Identifier.ValueText ?? target.Parameters.ElementAtOrDefault(i + offset)?.Name;
                    if (name != null) values[name] = Value(arg.Expression);
                }
            }
            if (target?.Symbol?.MethodKind == MethodKind.PropertySet && e.Parent is AssignmentExpressionSyntax assignment)
                values = new() { ["value"] = Value(assignment.Right) };
            var nameText = e is InvocationExpressionSyntax invocation ? invocation.Expression.ToString() : target!.Label;
            yield return new("call", nameText, Line(e), target?.Id, Args: values, Binding: binding,
                Result: target != null ? e.Span.End : null);
        }
    }

    IEnumerable<Step> Effect(SemanticModel model, ExpressionSyntax expr)
    {
        foreach (var step in Calls(model, expr)) yield return step;
        if (expr is AssignmentExpressionSyntax a)
            yield return new("assign", a.ToString(), Line(a), Name: a.Left.ToString(),
                Expr: a.IsKind(SyntaxKind.SimpleAssignmentExpression) ? Value(a.Right) : null);
        else if (expr is ThrowExpressionSyntax)
            yield return new("throw", expr.ToString(), Line(expr));
        else if (expr is not (InvocationExpressionSyntax or AwaitExpressionSyntax))
            yield return new("opaque", expr.ToString(), Line(expr), Yes: []);
    }

    // Lower an ordered constant-pattern switch to nested decisions. For more
    // complex patterns, keep dependencies but do not guess an execution path.
    IEnumerable<Step> Switch(SemanticModel model, SwitchExpressionSyntax expr)
    {
        if (expr.Arms.Count > 20 || expr.Arms.Any(a => a.WhenClause != null ||
            a.Pattern is not (ConstantPatternSyntax or DiscardPatternSyntax)))
        {
            yield return new("opaque", expr.GoverningExpression + " switch", Line(expr),
                Yes: Calls(model, expr).ToArray());
            yield break;
        }
        foreach (var call in Calls(model, expr.GoverningExpression)) yield return call;
        Step[] rest = [new("throw", "No switch arm matched", Line(expr))];
        foreach (var arm in expr.Arms.Reverse())
        {
            var yes = Describe(model, arm.Expression).ToArray();
            if (arm.Pattern is DiscardPatternSyntax) rest = yes;
            else if (arm.Pattern is ConstantPatternSyntax c)
            {
                var condition = new { op = "==", left = Value(expr.GoverningExpression), right = Value(c.Expression) };
                rest = [new("branch", $"{expr.GoverningExpression} == {c.Expression}", Line(arm),
                    Yes: yes, No: rest, Expr: condition)];
            }
        }
        foreach (var step in rest) yield return step;
    }

    IEnumerable<Step> Describe(SemanticModel model, SyntaxNode n)
    {
        switch (n)
        {
            case CompilationUnitSyntax unit:
                foreach (var global in unit.Members.OfType<GlobalStatementSyntax>())
                    foreach (var step in Describe(model, global.Statement)) yield return step;
                break;
            case BlockSyntax block:
                foreach (var st in block.Statements)
                    foreach (var step in Describe(model, st)) yield return step;
                break;
            case LocalFunctionStatementSyntax:
                break;
            case IfStatementSyntax test:
                foreach (var step in Calls(model, test.Condition)) yield return step;
                yield return new("branch", test.Condition.ToString(), Line(test),
                    Yes: Describe(model, test.Statement).ToArray(),
                    No: test.Else == null ? [] : Describe(model, test.Else.Statement).ToArray(), Expr: Value(test.Condition));
                break;
            case SwitchExpressionSyntax choice:
                foreach (var step in Switch(model, choice)) yield return step;
                break;
            case ConditionalExpressionSyntax ternary:
                foreach (var step in Calls(model, ternary.Condition)) yield return step;
                yield return new("branch", ternary.Condition.ToString(), Line(ternary),
                    Yes: Describe(model, ternary.WhenTrue).ToArray(),
                    No: Describe(model, ternary.WhenFalse).ToArray(), Expr: Value(ternary.Condition));
                break;
            case ReturnStatementSyntax { Expression: not null } ret:
                foreach (var step in Describe(model, ret.Expression)) yield return step;
                break;
            case ReturnStatementSyntax:
                yield return new("return", "return", Line(n));
                break;
            case ThrowStatementSyntax or ThrowExpressionSyntax:
                foreach (var step in Calls(model, n)) yield return step;
                yield return new("throw", n.ToString().TrimEnd(';'), Line(n));
                break;
            case ExpressionSyntax expr:
                foreach (var step in Calls(model, expr)) yield return step;
                yield return new("return", expr.ToString(), Line(n), Expr: Value(expr));
                break;
            case LocalDeclarationStatementSyntax d when d.Declaration.Variables.Count == 1:
                var v = d.Declaration.Variables[0];
                foreach (var step in Calls(model, d)) yield return step;
                yield return new("assign", v.ToString(), Line(v), Name: v.Identifier.ValueText, Expr: Value(v.Initializer?.Value));
                break;
            case ExpressionStatementSyntax s:
                foreach (var step in Effect(model, s.Expression)) yield return step;
                break;
            default:
                // Preserve relationships in unsupported control structures without
                // suggesting that all calls necessarily run, or run in this order.
                yield return new("opaque", n.ToString().Split('\n')[0].Trim(), Line(n), Yes: Calls(model, n).ToArray());
                break;
        }
    }
}
