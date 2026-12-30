using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

sealed partial class Analyzer
{
    sealed record Site(INamedTypeSymbol Type, Origin Origin, string? Project);
    sealed record Results(Site[] Sites, bool Complete);
    sealed record Gate(ExpressionSyntax Test, bool Negate);
    static readonly Results UnknownFactory = new([], false);

    static bool Exits(StatementSyntax s) => s switch
    {
        ReturnStatementSyntax or ThrowStatementSyntax => true,
        BlockSyntax block => block.Statements.LastOrDefault() is { } last && Exits(last),
        IfStatementSyntax { Else: { } other } test => Exits(test.Statement) && Exits(other.Statement),
        _ => false
    };

    // Include previous early exits. In "if (premium) return X; return Y",
    // Y has a real negative guard despite having no enclosing else clause.
    static Gate[] Guards(SyntaxNode site)
    {
        var conditions = new List<Gate>();
        for (var n = site; n.Parent != null; n = n.Parent)
        {
            if (n.Parent is BaseMethodDeclarationSyntax or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                break;
            if (n.Parent is IfStatementSyntax branch && n != branch.Condition)
                conditions.Add(new(branch.Condition, n is ElseClauseSyntax));
            if (n.Parent is ConditionalExpressionSyntax ternary && n != ternary.Condition)
                conditions.Add(new(ternary.Condition, n == ternary.WhenFalse));
            if (n.Parent is not BlockSyntax block || n is not StatementSyntax current) continue;
            for (int i = block.Statements.IndexOf(current) - 1; i >= 0; i--)
            {
                if (block.Statements[i] is not IfStatementSyntax previous) continue;
                if (Exits(previous.Statement)) conditions.Add(new(previous.Condition, true));
                else if (previous.Else != null && Exits(previous.Else.Statement))
                    conditions.Add(new(previous.Condition, false));
            }
        }
        conditions.Reverse();
        return conditions.ToArray();
    }

    static string? GuardText(Gate[] gates)
    {
        if (gates.Length == 0) return null;
        return string.Join(" && ", gates.Select(g => (g.Negate ? "!" : "") + "(" +
            g.Test.ReplaceTrivia(g.Test.DescendantTrivia(), (_, _) => default).NormalizeWhitespace().ToString() + ")"));
    }

    // Only translate predicates whose values come from the caller. A flag
    // service, database lookup or unknown local cannot be settled by JSON.
    static object? Predicate(ExpressionSyntax e, Definition method, InvocationExpressionSyntax invocation, int offset)
    {
        object? Read(ExpressionSyntax expression) => Predicate(expression, method, invocation, offset);
        switch (Unwrap(e))
        {
            case LiteralExpressionSyntax literal: return Value(literal);
            case IdentifierNameSyntax id when method.Model.GetSymbolInfo(id).Symbol is IParameterSymbol parameter:
                return Value(Argument(invocation, parameter.Name, parameter.Ordinal - offset));
            case MemberAccessExpressionSyntax access:
                {
                    var parts = new Stack<string>();
                    ExpressionSyntax root = access;
                    while (root is MemberAccessExpressionSyntax member)
                    {
                        parts.Push(member.Name.Identifier.ValueText);
                        root = member.Expression;
                    }
                    if (root is not IdentifierNameSyntax name ||
                        method.Model.GetSymbolInfo(name).Symbol is not IParameterSymbol p) return null;
                    var input = Argument(invocation, p.Name, p.Ordinal - offset);
                    while (input is MemberAccessExpressionSyntax member)
                    {
                        parts.Push(member.Name.Identifier.ValueText);
                        input = member.Expression;
                    }
                    if (input is not IdentifierNameSyntax variable) return null;
                    parts.Push(variable.Identifier.ValueText);
                    return new { path = string.Join('.', parts) };
                }
            case PrefixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.LogicalNotExpression) &&
                    Read(unary.Operand) is { } operand:
                return new { op = "!", right = operand };
            case BinaryExpressionSyntax b when b.OperatorToken.Text is "==" or "!=" or ">=" or "<=" or
                    ">" or "<" or "&&" or "||" && Read(b.Left) is { } left && Read(b.Right) is { } right:
                return new { op = b.OperatorToken.Text, left, right };
            case IsPatternExpressionSyntax { Pattern: ConstantPatternSyntax c } p
                    when Read(p.Expression) is { } value && Read(c.Expression) is { } constant:
                return new { op = "==", left = value, right = constant };
            default: return null;
        }
    }

    static object? Condition(Gate[] gates, Definition factory, InvocationExpressionSyntax call, int offset)
    {
        object? result = null;
        foreach (var gate in gates)
        {
            var value = Predicate(gate.Test, factory, call, offset);
            if (value == null) return null;
            if (gate.Negate) value = new { op = "!", right = value };
            result = result == null ? value : new { op = "&&", left = result, right = value };
        }
        return result;
    }

    static string[]? Components(SemanticModel model, ExpressionSyntax value)
    {
        if (value is not BaseObjectCreationExpressionSyntax creation) return null;
        var types = creation.DescendantNodes(Traverse).OfType<BaseObjectCreationExpressionSyntax>()
            .Select(c => model.GetTypeInfo(c).Type?.ToDisplayString()).OfType<string>().Distinct().ToArray();
        return types.Length == 0 ? null : types;
    }

    Site Allocation(Definition method, ExpressionSyntax e, INamedTypeSymbol type,
        InvocationExpressionSyntax? invocation = null, int offset = 0, string? parent = null)
    {
        var gates = Guards(e);
        var origin = new Origin(type.ToDisplayString(), method.Owner + "." + (method.Symbol?.Name ?? method.Label),
            e.SyntaxTree.FilePath, Line(e), GuardText(gates), Components(method.Model, e),
            invocation == null ? null : Condition(gates, method, invocation, offset),
            constructionSites.GetValueOrDefault(e), parent);
        return new(type, origin, projects.Owner(e.SyntaxTree));
    }

    Results FactorySources(SemanticModel model, ExpressionSyntax? expression, string? project)
    {
        if (expression == null) return UnknownFactory;
        var value = Unwrap(expression);
        for (int i = 0; i < 6; i++)
        {
            if (value is IdentifierNameSyntax id && LocalValue(model, id) is { } assigned) value = Unwrap(assigned);
            else if (value is AwaitExpressionSyntax awaited) value = Unwrap(awaited.Expression);
            else if (value is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax
                { Name.Identifier.ValueText: "ConfigureAwait" } access
            }) value = Unwrap(access.Expression);
            else break;
        }
        if (value is not InvocationExpressionSyntax call ||
            model.GetSymbolInfo(call).Symbol is not IMethodSymbol symbol) return UnknownFactory;
        var key = (symbol.ReducedFrom ?? symbol).OriginalDefinition;
        Definition[] methodsToInspect;
        if (symbol.IsAbstract || symbol.IsVirtual || symbol.ContainingType.TypeKind == TypeKind.Interface)
            methodsToInspect = Implementations(symbol).Where(c => projects.CanSupply(project, c.Receiver.Project))
                .Select(c => c.Method).DistinctBy(m => m.Id).ToArray();
        else if (methods.TryGetValue(key, out var direct)) methodsToInspect = [direct];
        else return UnknownFactory;
        var sites = new List<Site>();
        var complete = methodsToInspect.Length == 1;
        foreach (var method in methodsToInspect)
        {
            var body = Scope(method)!;
            var returns = body is ExpressionSyntax expr ? [expr] :
                body.DescendantNodes(Traverse).OfType<ReturnStatementSyntax>().Select(r => r.Expression)
                    .OfType<ExpressionSyntax>().ToArray();
            if (returns.Length == 0) complete = false;
            foreach (var result in returns) Collect(result);

            void Collect(ExpressionSyntax result, int depth = 0)
            {
                if (depth > 8) { complete = false; return; }
                result = Unwrap(result);
                switch (result)
                {
                    case ThrowExpressionSyntax: return;
                    case ConditionalExpressionSyntax conditional:
                        Collect(conditional.WhenTrue, depth + 1);
                        Collect(conditional.WhenFalse, depth + 1);
                        return;
                    case SwitchExpressionSyntax choice:
                        foreach (var arm in choice.Arms) Collect(arm.Expression, depth + 1);
                        return;
                    case InvocationExpressionSyntax
                    {
                        Expression: MemberAccessExpressionSyntax
                        {
                            Name.Identifier.ValueText: "FromResult", Expression: IdentifierNameSyntax
                            { Identifier.ValueText: "Task" or "ValueTask" }
                        }
                    } from when from.ArgumentList.Arguments.Count == 1:
                        Collect(from.ArgumentList.Arguments[0].Expression, depth + 1);
                        return;
                    case BaseObjectCreationExpressionSyntax creation when method.Model.GetTypeInfo(creation).Type
                        is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } type:
                        sites.Add(Allocation(method, creation, type, call, symbol.ReducedFrom == null ? 0 : 1));
                        return;
                    case IdentifierNameSyntax local when method.Model.GetSymbolInfo(local).Symbol is ILocalSymbol variable:
                        // All simple assignments contribute candidates. Escapes,
                        // out/ref and mutation in closures preclude pruning.
                        if (depth > 0) { complete = false; return; }
                        var start = sites.Count;
                        if (variable.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is
                            VariableDeclaratorSyntax { Initializer.Value: { } initial }) Collect(initial, depth + 1);
                        foreach (var reference in body.DescendantNodes().OfType<IdentifierNameSyntax>())
                        {
                            if (reference.Identifier.ValueText != variable.Name ||
                                !SymbolEqualityComparer.Default.Equals(method.Model.GetSymbolInfo(reference).Symbol, variable))
                                continue;
                            if (reference.Parent is AssignmentExpressionSyntax a && a.Left == reference)
                            {
                                if (!a.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                                    a.Ancestors().TakeWhile(n => n != body).Any(n => !Traverse(n)))
                                    complete = false;
                                else Collect(a.Right, depth + 1);
                            }
                            if (reference.Parent is ArgumentSyntax arg && arg.RefKindKeyword.RawKind != 0)
                                complete = false;
                        }
                        if (sites.Count == start) complete = false;
                        return;
                    default: complete = false; return;
                }
            }
        }
        // Never allow an incomplete set of return paths to drive a scenario.
        return new(complete ? sites.ToArray() : sites.Select(s => s with
        { Origin = s.Origin with { When = null } }).ToArray(), complete && sites.Count != 0);
    }
}
