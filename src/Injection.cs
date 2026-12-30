using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

sealed partial class Analyzer
{
    // One hop from constructor (including primary constructors) to a field or
    // property. A method parameter without a DI attribute may be supplied by
    // arbitrary client code, even when its type also appears in the container.
    sealed record Injection(string? Key);
    const string Dynamic = "(dynamic)";
    readonly Dictionary<ISymbol, Injection> injected = new(SymbolEqualityComparer.Default);

    static ExpressionSyntax Unwrap(ExpressionSyntax expr) => expr switch
    {
        ParenthesizedExpressionSyntax p => Unwrap(p.Expression),
        PostfixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.SuppressNullableWarningExpression) => Unwrap(p.Operand),
        BinaryExpressionSyntax b when b.IsKind(SyntaxKind.CoalesceExpression) && b.Right is ThrowExpressionSyntax => Unwrap(b.Left),
        _ => expr
    };

    static ExpressionSyntax? Receiver(ExpressionSyntax call) => call switch
    {
        InvocationExpressionSyntax invocation => Receiver(invocation.Expression),
        MemberAccessExpressionSyntax access => Unwrap(access.Expression),
        MemberBindingExpressionSyntax binding => binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression,
        _ => null
    };

    Injection? InjectionOf(SemanticModel model, ExpressionSyntax expression, int depth = 0)
    {
        if (depth > 4) return null;
        var receiver = Unwrap(expression);
        if (receiver is InvocationExpressionSyntax resolve)
        {
            var name = ShortName(resolve.Expression);
            if (name is "GetRequiredKeyedService" or "GetKeyedService" or "GetKeyedServices")
            {
                var arg = resolve.ArgumentList.Arguments.LastOrDefault()?.Expression;
                return new(arg == null ? Dynamic : model.GetConstantValue(arg).Value?.ToString() ?? Dynamic);
            }
            if (name is "GetService" or "GetRequiredService" or "GetServices") return new(null);
            if (ActivationType(model, resolve) != null)
            {
                var args = resolve.ArgumentList.Arguments;
                var key = args.FirstOrDefault()?.Expression;
                if (name is "ResolveNamed" or "ResolveKeyed" || name == "Resolve" && Literal(key) != null)
                    return new(TextValue(model, key) ?? Dynamic);
                return new(null);
            }
        }
        var symbol = model.GetSymbolInfo(receiver).Symbol;
        if (symbol == null) return null;
        if (injected.TryGetValue(symbol, out var injection)) return injection;
        foreach (var attribute in symbol.GetAttributes())
        {
            if (attribute.AttributeClass?.Name == "FromKeyedServicesAttribute")
                return new(attribute.ConstructorArguments.FirstOrDefault().Value?.ToString() ?? Dynamic);
            if (attribute.AttributeClass?.Name is "FromServicesAttribute" or "InjectAttribute") return new(null);
        }
        if (symbol is IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor } })
            return new(null);
        if (symbol is ILocalSymbol local && local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is { } definition)
        {
            // Trace an injection through foreach (IEnumerable<T>) and a simple
            // local alias. Do not follow a reference to a different source tree.
            var source = definition switch
            {
                ForEachStatementSyntax loop => loop.Expression,
                VariableDeclaratorSyntax variable => variable.Initializer?.Value,
                _ => null
            };
            if (source != null && source.SyntaxTree == model.SyntaxTree) return InjectionOf(model, source, depth + 1);
        }
        return null;
    }

    void RecordInitializer(SemanticModel model, SyntaxNode variable, ExpressionSyntax value)
    {
        if (model.GetDeclaredSymbol(variable) is { } symbol && InjectionOf(model, value) is { } injection)
            injected[symbol] = injection;
    }

    void RecordInjection(SemanticModel model, AssignmentExpressionSyntax assignment)
    {
        if (assignment.Left is not (IdentifierNameSyntax or MemberAccessExpressionSyntax) ||
            !assignment.Ancestors().Any(n => n is ConstructorDeclarationSyntax)) return;
        var field = model.GetSymbolInfo(assignment.Left).Symbol;
        if (field is not (IFieldSymbol or IPropertySymbol)) return;
        if (InjectionOf(model, assignment.Right) is { } injection)
        {
            if (injected.TryGetValue(field, out var previous) && previous != injection) injection = new(Dynamic);
            injected[field] = injection;
        }
    }
}
