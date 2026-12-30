using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

sealed partial class Analyzer
{
    // Attach the callback to the *caller*, not the shared wrapper. Otherwise
    // changing one closure would flag every unrelated caller of the wrapper.
    readonly Dictionary<ExpressionSyntax, List<Step>> callbacks = [];
    sealed record Invocation(Definition Wrapper, IParameterSymbol Parameter, InvocationExpressionSyntax Invoke,
        bool Conditional, bool ForwardsResult);

    static ExpressionSyntax? DelegateReceiver(InvocationExpressionSyntax call) =>
        ShortName(call.Expression) == "Invoke" ? Receiver(call) : call.Expression as IdentifierNameSyntax;

    static SyntaxNode? Scope(Definition def) =>
        def.Body is AnonymousFunctionExpressionSyntax a ? a.Body : def.Body;

    static IEnumerable<InvocationExpressionSyntax> Invocations(Definition def) =>
        Scope(def)?.DescendantNodesAndSelf(Traverse).OfType<InvocationExpressionSyntax>() ?? [];

    static bool DirectReturn(InvocationExpressionSyntax call)
    {
        SyntaxNode n = call;
        while (n.Parent is AwaitExpressionSyntax or ParenthesizedExpressionSyntax ||
            n.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } ||
            n.Parent is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax
                { Name.Identifier.ValueText: "ConfigureAwait" }
            })
            n = n.Parent;
        return n.Parent is ReturnStatementSyntax or ArrowExpressionClauseSyntax;
    }

    void BindCallbacks()
    {
        var wrappers = new Dictionary<ISymbol, List<Invocation>>(SymbolEqualityComparer.Default);
        var names = new HashSet<string>();
        foreach (var def in definitions.Values)
        {
            if (def.Symbol is not { } method || !method.Parameters.Any(p => p.Type.TypeKind == TypeKind.Delegate))
                continue;
            foreach (var call in Invocations(def))
            {
                if (DelegateReceiver(call) is not IdentifierNameSyntax id ||
                    def.Model.GetSymbolInfo(id).Symbol is not IParameterSymbol { Type.TypeKind: TypeKind.Delegate } p ||
                    !SymbolEqualityComparer.Default.Equals(p.ContainingSymbol, method)) continue;
                var conditional = Guards(call).Length != 0 || call.Ancestors().TakeWhile(a => a != def.Source).Any(a =>
                    a is IfStatementSyntax or SwitchSectionSyntax or SwitchExpressionArmSyntax or ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                    or ConditionalExpressionSyntax or ConditionalAccessExpressionSyntax or CatchClauseSyntax ||
                    a is BinaryExpressionSyntax binary && binary.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression);
                if (!wrappers.TryGetValue(method.OriginalDefinition, out var list))
                    wrappers[method.OriginalDefinition] = list = [];
                list.Add(new(def, p, call, conditional, DirectReturn(call)));
                names.Add(method.Name);
            }
        }

        // A queue also discovers delegates invoked inside another callback.
        var queue = new Queue<Definition>(definitions.Values);
        var closures = new Dictionary<AnonymousFunctionExpressionSyntax, Definition>();
        while (queue.TryDequeue(out var def))
        {
            var model = def.Model;
            int index = 0;
            foreach (var call in Invocations(def))
            {
                if (names.Contains(ShortName(call.Expression)))
                {
                    var invoked = model.GetSymbolInfo(call);
                    var method = invoked.Symbol as IMethodSymbol ?? (invoked.CandidateSymbols.Length == 1
                        ? invoked.CandidateSymbols[0] as IMethodSymbol : null);
                    if (method == null || !wrappers.TryGetValue((method.ReducedFrom ?? method).OriginalDefinition, out var uses))
                        continue;
                    foreach (var use in uses)
                    {
                        var param = use.Parameter;
                        var offset = method.ReducedFrom == null ? 0 : 1;
                        var position = param.Ordinal - offset;
                        var argument = Argument(call, param.Name, position);
                        if (argument == null) continue;
                        var body = use.Wrapper;
                        var gates = Guards(use.Invoke);
                        var site = new Callback($"{body.Owner}.{body.Label}", param.Name, use.Invoke.SyntaxTree.FilePath,
                            Line(use.Invoke), use.Conditional, false, GuardText(gates),
                            Condition(gates, body, call, offset));
                        Link(argument, use.Invoke.ArgumentList.Arguments, site, use.ForwardsResult, use, offset);
                    }
                }
                else if (DelegateReceiver(call) is IdentifierNameSyntax local &&
                    model.GetSymbolInfo(local).Symbol is ILocalSymbol { Type.TypeKind: TypeKind.Delegate } &&
                    LocalValue(model, local) is { } source)
                {
                    Link(source, call.ArgumentList.Arguments,
                        new("delegate", local.Identifier.ValueText, call.SyntaxTree.FilePath, Line(call),
                            call.Expression is MemberBindingExpressionSyntax, false), true, null);
                }

                void Link(ExpressionSyntax arg, SeparatedSyntaxList<ArgumentSyntax> supplied,
                    Callback site, bool forward, Invocation? use, int offset = 0)
                {
                    arg = Unwrap(arg);
                    if (arg is IdentifierNameSyntax alias && LocalValue(model, alias) is { } value) arg = Unwrap(value);
                    Definition? target;
                    if (arg is AnonymousFunctionExpressionSyntax lambda)
                    {
                        if (!closures.TryGetValue(lambda, out target))
                        {
                            var parameters = lambda switch
                            {
                                SimpleLambdaExpressionSyntax simple => Parameters([simple.Parameter]),
                                ParenthesizedLambdaExpressionSyntax list => Parameters(list.ParameterList.Parameters),
                                AnonymousMethodExpressionSyntax { ParameterList: { } list } => Parameters(list.Parameters),
                                _ => []
                            };
                            var id = $"callback:{def.Id}:{++index}";
                            var name = (def.Symbol?.Name ?? def.Label) + " · " + site.Parameter;
                            target = new(id, "", name, def.Owner, lambda, lambda, parameters, model, null);
                            Register(target);
                            closures[lambda] = target;
                            queue.Enqueue(target);
                        }
                        site = site with { Captures = true };
                    }
                    else
                    {
                        if (model.GetSymbolInfo(arg).Symbol is not IMethodSymbol handler ||
                            !methods.TryGetValue(handler.OriginalDefinition, out target)) return;
                    }
                    var args = new Dictionary<string, object?>();
                    for (int i = 0; i < target.Parameters.Length; i++)
                    {
                        ExpressionSyntax? expression = supplied.ElementAtOrDefault(i)?.Expression;
                        if (use != null && expression is IdentifierNameSyntax id &&
                            use.Wrapper.Model.GetSymbolInfo(id).Symbol is IParameterSymbol forwarded)
                            expression = Argument(call, forwarded.Name, forwarded.Ordinal - offset);
                        else if (use != null && expression is not LiteralExpressionSyntax) expression = null;
                        args[target.Parameters[i].Name] = Value(expression);
                    }
                    if (!callbacks.TryGetValue(call, out var steps)) callbacks[call] = steps = [];
                    steps.Add(new("call", site.Parameter + "()", Line(arg), target.Id, Args: args,
                        Binding: "callback", Result: forward ? call.Span.End : null, Callback: site));
                }
            }
        }
    }

    static ExpressionSyntax? Argument(InvocationExpressionSyntax call, string name, int index)
    {
        if (index == -1) return Receiver(call);
        var args = call.ArgumentList.Arguments;
        return args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == name)?.Expression ??
            (index >= 0 && index < args.Count && args[index].NameColon == null ? args[index].Expression : null);
    }
}
