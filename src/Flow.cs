using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

sealed partial class Analyzer
{
    Binding Resolve(SemanticModel model, ExpressionSyntax expression)
    {
        var info = model.GetSymbolInfo(expression);
        var symbol = info.Symbol switch
        {
            IPropertySymbol prop => expression.Parent is AssignmentExpressionSyntax a && a.Left == expression
                ? prop.SetMethod : prop.GetMethod,
            IMethodSymbol method => method,
            _ => null
        };
        if (symbol != null)
        {
            var key = (symbol.ReducedFrom ?? symbol).OriginalDefinition;
            if (!symbol.IsStatic && symbol.ContainingType != null &&
                (symbol.ContainingType.TypeKind == TypeKind.Interface ||
                    ((symbol.IsAbstract || symbol.IsVirtual || symbol.IsOverride) &&
                        !symbol.IsSealed && symbol.ContainingType.SpecialType != SpecialType.System_Object &&
                        Receiver(expression) is not BaseExpressionSyntax)))
                return Dispatch(model, expression, symbol);
            if (methods.TryGetValue(key, out var direct))
            {
                // A sealed or non-virtual method has one implementation, but
                // its receiver can still carry different constructor arguments.
                if (!symbol.IsStatic && symbol.ContainingType != null && symbol.MethodKind == MethodKind.Ordinary &&
                    Receiver(expression) is InvocationExpressionSyntax factory)
                {
                    var source = FactorySources(model, factory, projects.Owner(expression.SyntaxTree));
                    var origins = source.Sites.Where(s => s.Origin.Site != null).Select(s => s.Origin).ToArray();
                    if (origins.Length > 0)
                        return new(direct, "symbol", [new(direct.Id, "factory return", Origins: origins)],
                            symbol.ContainingType.ToDisplayString());
                }
                return new(direct, "symbol", Reduced: symbol.ReducedFrom != null);
            }
            return new(null, null);
        }
        // A method group on an unresolved ASP.NET builder has no delegate type.
        var candidatesInSource = info.CandidateSymbols.OfType<IMethodSymbol>()
            .Select(s => methods.GetValueOrDefault(s.OriginalDefinition)).OfType<Definition>().Distinct().ToList();
        if (candidatesInSource.Count == 1) return new(candidatesInSource[0], "candidate");
        return new(null, null);
    }

    // Only export a closed set of expressions. The viewer never evaluates source text.
    static object? Value(ExpressionSyntax? e) => e switch
    {
        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.NullLiteralExpression) => new { literal = true, isNull = true },
        LiteralExpressionSyntax l => new { literal = true, value = l.Token.Value },
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax
            { Name.Identifier.ValueText: "ConfigureAwait" } access } => Value(access.Expression),
        InvocationExpressionSyntax call => new { result = call.Span.End },
        IdentifierNameSyntax id => new { path = id.Identifier.ValueText },
        MemberAccessExpressionSyntax m when m.DescendantNodes().All(n => n is IdentifierNameSyntax or MemberAccessExpressionSyntax)
            => new { path = m.ToString() },
        ParenthesizedExpressionSyntax p => Value(p.Expression),
        AwaitExpressionSyntax awaited => Value(awaited.Expression),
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
        n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or TypeDeclarationSyntax or
            InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } });

    bool IsPropertyReference(ExpressionSyntax e) => properties.Count > 0 && e switch
    {
        _ when e.Parent is InvocationExpressionSyntax call && call.Expression == e => false,
        MemberAccessExpressionSyntax member => properties.Contains(member.Name.Identifier.ValueText),
        IdentifierNameSyntax id when id.Parent is not MemberAccessExpressionSyntax => properties.Contains(id.Identifier.ValueText),
        _ => false
    };

    IEnumerable<Step> Calls(SemanticModel model, SyntaxNode source)
    {
        if (source is LiteralExpressionSyntax or ThisExpressionSyntax or BaseExpressionSyntax) yield break;
        var expressions = source.DescendantNodesAndSelf(Traverse)
            .OfType<ExpressionSyntax>().Where(x => x is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax ||
                x is AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "CommandText" } } ||
                IsPropertyReference(x))
            .OrderBy(x => x.Span.End);
        foreach (var e in expressions)
        {
            if (e is AssignmentExpressionSyntax assignmentText)
            {
                foreach (var dependency in SqlDependencies(model, assignmentText)) yield return dependency;
                continue;
            }
            if (e is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } })
                continue;
            if (e is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax) &&
                model.GetSymbolInfo(e).Symbol is not IPropertySymbol) continue;
            var resolved = Resolve(model, e);
            var target = resolved.Target;
            if (target == null && resolved.Choices == null && e is not InvocationExpressionSyntax)
            {
                if (e is BaseObjectCreationExpressionSyntax)
                    foreach (var dependency in SqlDependencies(model, e)) yield return dependency;
                continue;
            }
            var arguments = (e as InvocationExpressionSyntax)?.ArgumentList ?? (e as BaseObjectCreationExpressionSyntax)?.ArgumentList;
            Dictionary<string, object?>? Arguments(Definition? method)
            {
                if (method == null || arguments == null) return null;
                var args = new Dictionary<string, object?>();
                var offset = 0;
                if (e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } &&
                    resolved.Reduced && method.Parameters.Length > 0)
                {
                    args[method.Parameters[0].Name] = Value(access.Expression);
                    offset++;
                }
                for (int i = 0; i < arguments.Arguments.Count; i++)
                {
                    var arg = arguments.Arguments[i];
                    var name = arg.NameColon?.Name.Identifier.ValueText ?? method.Parameters.ElementAtOrDefault(i + offset)?.Name;
                    if (name != null) args[name] = Value(arg.Expression);
                }
                return args;
            }
            var values = Arguments(target);
            var choices = target == null && resolved.Choices != null
                ? resolved.Choices.Select(c => c with { Args = Arguments(definitions[c.Target]) }).ToArray()
                : resolved.Choices;
            if (target?.Symbol?.MethodKind == MethodKind.PropertySet && e.Parent is AssignmentExpressionSyntax assignment)
                values = new() { ["value"] = Value(assignment.Right) };
            var nameText = e is InvocationExpressionSyntax invocation ? invocation.Expression.ToString() : target?.Label ?? e.ToString();
            callbacks.TryGetValue(e, out var invoked);
            if (invoked == null || invoked[0].Callback!.Via != "delegate")
                yield return new("call", nameText, Line(e), target?.Id, Args: values, Binding: resolved.Reason,
                    Result: target != null || choices != null ? e.Span.End : null, Choices: choices, Contract: resolved.Contract);
            if (invoked != null)
                foreach (var callback in invoked) yield return callback;
            if (activations.TryGetValue(e, out var activation)) yield return activation;
            if (e is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax)
                foreach (var dependency in SqlDependencies(model, e)) yield return dependency;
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

    // A boolean wrapper must preserve definite assignment and null-state
    // analysis. Restrict it to simple boolean reads and numeric comparisons.
    static int? ConditionalDecision(SemanticModel model, ConditionalExpressionSyntax expr)
    {
        static bool Read(ExpressionSyntax e) => e is IdentifierNameSyntax or LiteralExpressionSyntax ||
            e is MemberAccessExpressionSyntax access && Read(access.Expression);
        bool Numeric(ExpressionSyntax e) => Read(e) && model.GetTypeInfo(e).Type?.SpecialType is
            SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16 or
            SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64 or
            SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal;
        var test = expr.Condition;
        if (model.GetTypeInfo(test).Type?.SpecialType != SpecialType.System_Boolean) return null;
        return Read(test) || test is BinaryExpressionSyntax b && Numeric(b.Left) && Numeric(b.Right)
            ? expr.SpanStart : null;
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
                    No: test.Else == null ? [] : Describe(model, test.Else.Statement).ToArray(), Expr: Value(test.Condition), Decision: test.SpanStart);
                break;
            case SwitchExpressionSyntax choice:
                foreach (var step in Switch(model, choice)) yield return step;
                break;
            case ConditionalExpressionSyntax ternary:
                foreach (var step in Calls(model, ternary.Condition)) yield return step;
                yield return new("branch", ternary.Condition.ToString(), Line(ternary),
                    Yes: Describe(model, ternary.WhenTrue).ToArray(),
                    No: Describe(model, ternary.WhenFalse).ToArray(), Expr: Value(ternary.Condition),
                    Decision: ConditionalDecision(model, ternary));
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
