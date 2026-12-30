using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

sealed partial class Analyzer
{
    // Resolve activations by convention only at a container boundary. Ordinary
    // application methods named Get or Resolve must not become registrations.
    static bool IsContainer(SemanticModel model, InvocationExpressionSyntax call)
    {
        if (call.Expression is not MemberAccessExpressionSyntax access) return false;
        var type = model.GetTypeInfo(access.Expression).Type?.Name ?? ShortName(access.Expression);
        return new[] { "Container", "ServiceLocator", "ServiceProvider", "Resolver", "Registry" }
            .Any(suffix => type.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    static INamedTypeSymbol? ActivationType(SemanticModel model, InvocationExpressionSyntax call)
    {
        if (call.Expression is not MemberAccessExpressionSyntax { Name: GenericNameSyntax name } ||
            name.Identifier.ValueText is not ("GetObject" or "Resolve" or "ResolveNamed" or "ResolveKeyed"
                or "GetInstance" or "CreateInstance") || name.TypeArgumentList.Arguments.Count != 1) return null;
        if (!IsContainer(model, call) && ((MemberAccessExpressionSyntax)call.Expression).Expression.ToString()
            is not ("Activator" or "ActivatorUtilities")) return null;
        return model.GetTypeInfo(name.TypeArgumentList.Arguments[0]).Type as INamedTypeSymbol;
    }

    void DiscoverContainerRegistration(SemanticModel model, InvocationExpressionSyntax call, string name)
    {
        if (!IsContainer(model, call)) return;
        var member = (MemberAccessExpressionSyntax)call.Expression;
        var arguments = call.ArgumentList.Arguments.Select(a => a.Expression).ToArray();
        var types = member.Name is GenericNameSyntax g ? g.TypeArgumentList.Arguments.ToArray() :
            arguments.OfType<TypeOfExpressionSyntax>().Select(t => t.Type).ToArray();
        var first = arguments.LastOrDefault();
        var service = types.Length > 0 ? model.GetTypeInfo(types[0]).Type as INamedTypeSymbol :
            (model.GetSymbolInfo(call).Symbol as IMethodSymbol)?.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
        if (service == null || service.TypeKind == TypeKind.Error) return;
        var concrete = types.Length > 1 ? model.GetTypeInfo(types[1]).Type as INamedTypeSymbol :
            name == "RegisterInstance" && first != null ? model.GetTypeInfo(first).Type as INamedTypeSymbol :
            name == "RegisterFactory" && first is LambdaExpressionSyntax { Body: ExpressionSyntax body }
                ? model.GetTypeInfo(body).Type as INamedTypeSymbol : service;
        if (concrete is not { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false }) concrete = null;
        var named = call.ArgumentList.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "name");
        var key = named?.Expression ?? arguments.FirstOrDefault(a => Literal(a) != null &&
            (name != "RegisterInstance" || a != first));
        var guards = Guards(call);
        var lifetime = name switch
        {
            "RegisterInstance" or "RegisterSingleton" => "Singleton",
            "RegisterFactory" => "Factory",
            _ => "Container"
        };
        var via = call.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
        records.Add(new(service, concrete, new(service.ToDisplayString(), concrete?.ToDisplayString(), lifetime,
            key == null ? null : TextValue(model, key) ?? Dynamic, call.SyntaxTree.FilePath, Line(member.Name),
            projects.Owner(call.SyntaxTree), via, guards.Length != 0, service.IsUnboundGenericType,
            GuardText(guards)), call.Span.End));
    }

    // Index construction *evidence* separately from DI lifetimes. A value passed
    // through a locator can be replaced at run time, so it never excludes other
    // implementations on its own.
    readonly Dictionary<string, List<Site>> constructedWith = [];
    readonly Dictionary<string, List<(string Binding, string Source)>> forwardedFrom = [];
    readonly Dictionary<ExpressionSyntax, Step> activations = [];
    readonly Dictionary<ExpressionSyntax, string> constructionSites = [];

    void IndexConstructions()
    {
        foreach (var def in definitions.Values)
        {
            var model = def.Model;
            var body = Scope(def);
            if (body == null) continue;
            int ordinal = 0;
            string SiteId(ExpressionSyntax node)
            {
                if (!constructionSites.TryGetValue(node, out var key))
                    constructionSites[node] = key = $"{def.Id}#{++ordinal}";
                return key;
            }
            foreach (var expression in body.DescendantNodesAndSelf(Traverse).OfType<ExpressionSyntax>())
            {
                INamedTypeSymbol? consumer;
                SeparatedSyntaxList<ArgumentSyntax> arguments;
                if (expression is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments.Count: > 0 } creation)
                {
                    arguments = creation.ArgumentList.Arguments;
                    consumer = model.GetTypeInfo(creation).Type as INamedTypeSymbol;
                }
                else if (expression is InvocationExpressionSyntax call && ActivationType(model, call) is { } activated)
                {
                    arguments = call.ArgumentList.Arguments;
                    consumer = activated;
                    var constructors = activated.InstanceConstructors
                        .Where(c => c.Parameters.Length == arguments.Count &&
                            c.DeclaredAccessibility == Accessibility.Public)
                        .Select(c => methods.GetValueOrDefault(c.OriginalDefinition))
                        .OfType<Definition>().DistinctBy(m => m.Id).ToArray();
                    if (constructors.Length > 0)
                    {
                        var choices = constructors.Select(c => new Choice(c.Id, "possible construction")).ToArray();
                        activations[call] = new("call", "Construct " + activated.Name, Line(call),
                            Binding: "activation", Choices: choices, Contract: activated.ToDisplayString(),
                            Dependency: "Possible construction");
                    }
                }
                else continue;

                if (consumer == null || consumer.TypeKind == TypeKind.Error ||
                    consumer.DeclaringSyntaxReferences.Length == 0) continue;
                var type = TypeId(consumer);
                foreach (var arg in arguments)
                {
                    var value = Unwrap(arg.Expression);
                    var candidate = value switch
                    {
                        BaseObjectCreationExpressionSyntax obj => model.GetTypeInfo(obj).Type as INamedTypeSymbol,
                        InvocationExpressionSyntax resolve => ActivationType(model, resolve),
                        _ => null
                    };
                    if (candidate is { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false })
                    {
                        if (!constructedWith.TryGetValue(type, out var list)) constructedWith[type] = list = [];
                        // Keep the relationship between the outer construction
                        // and each supplied component, even on a single line.
                        var parent = SiteId(expression);
                        SiteId(value);
                        list.Add(Allocation(def, value, candidate, parent: parent));
                    }
                    else if (value is MemberAccessExpressionSyntax or IdentifierNameSyntax &&
                        model.GetTypeInfo(value).Type is INamedTypeSymbol { TypeKind: TypeKind.Interface } contract &&
                        model.GetSymbolInfo(value).Symbol is { ContainingType: { } source } &&
                        source.TypeKind != TypeKind.Error && TypeId(source) != type)
                    {
                        if (!forwardedFrom.TryGetValue(type, out var list)) forwardedFrom[type] = list = [];
                        var link = (TypeId(contract), TypeId(source));
                        if (!list.Contains(link)) list.Add(link);
                    }
                }
            }
        }
    }

    Site[] ConstructionSources(SemanticModel model, ExpressionSyntax? expression, string? project)
    {
        if (expression == null || InjectionOf(model, expression) == null ||
            model.GetTypeInfo(expression).Type is not INamedTypeSymbol
            { TypeKind: TypeKind.Interface } service) return [];
        if (model.GetSymbolInfo(expression).Symbol is not { ContainingType: { } owner }) return [];
        var binding = TypeId(service);
        var sites = new List<Site>();
        var visited = new HashSet<string>();
        void Visit(string id)
        {
            if (!visited.Add(id) || visited.Count > 64) return;
            if (constructedWith.TryGetValue(id, out var arguments))
                sites.AddRange(arguments.Where(s => projects.CanSupply(project, s.Project) &&
                    s.Type.AllInterfaces.Any(i => Compatible(i, service))));
            if (forwardedFrom.TryGetValue(id, out var links))
                foreach (var link in links)
                    if (link.Binding == binding) Visit(link.Source);
        }
        Visit(TypeId(owner));
        return sites.ToArray();
    }
}
