using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

record Registration(string Service, string? Implementation, string Lifetime, string? Key,
    string File, int Line, string? Project, string? Via, bool Conditional, bool OpenGeneric,
    string? Guard = null, int? Order = null);

record Choice(string Target, string Binding, Registration[]? Registrations = null, Origin[]? Origins = null,
    Dictionary<string, object?>? Args = null, int[]? RegistrationRefs = null);

record Origin(string Implementation, string Via, string File, int Line,
    string? Guard, string[]? Components, object? When = null, string? Site = null, string? Parent = null);

sealed partial class Analyzer
{
    sealed record Binding(Definition? Target, string? Reason, Choice[]? Choices = null, string? Contract = null, bool Reduced = false);

    // Registration syntax is evidence of a possible binding. Its presence does
    // not prove that the composition root executed it in a particular environment.
    sealed record Record(INamedTypeSymbol Service, INamedTypeSymbol? Implementation, Registration Declaration, int End,
        int Index = -1);
    readonly List<Record> records = [];
    readonly Dictionary<string, List<Record>> registrations = [];
    public IEnumerable<Registration> Registrations => records.Select(r => r.Declaration);

    // Generic definitions recur across hundreds of call sites. Avoid asking
    // Roslyn to format the same qualified name for every candidate comparison.
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<INamedTypeSymbol, string> typeNames = new();
    static string TypeId(INamedTypeSymbol type) => typeNames.GetValue(type.OriginalDefinition,
        static key => $"{key.ContainingAssembly?.Name}:{key.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}");

    void DiscoverRegistration(SemanticModel model, InvocationExpressionSyntax call)
    {
        var name = ShortName(call.Expression);
        if (name is "RegisterType" or "RegisterInstance" or "RegisterSingleton" or "RegisterFactory")
        {
            DiscoverContainerRegistration(model, call, name);
            return;
        }
        var prefix = name.StartsWith("TryAdd", StringComparison.Ordinal) ? "TryAdd" :
            name.StartsWith("Add", StringComparison.Ordinal) ? "Add" : "";
        var hosted = name == "AddHostedService";
        var lifetime = hosted ? "Singleton" : name[prefix.Length..];
        if (lifetime.StartsWith("Keyed", StringComparison.Ordinal)) lifetime = lifetime[5..];
        if (lifetime is not ("Scoped" or "Singleton" or "Transient")) return;
        var method = model.GetSymbolInfo(call).Symbol as IMethodSymbol;
        var builder = call.Expression as MemberAccessExpressionSyntax;
        if (method != null && !method.ContainingNamespace.ToDisplayString().StartsWith(
                "Microsoft.Extensions.DependencyInjection", StringComparison.Ordinal)) return;
        if (prefix == "")
        {
            // A standalone ServiceDescriptor is data. Only count a descriptor
            // passed into a recognized operation on an IServiceCollection.
            var outer = call.Ancestors().OfType<InvocationExpressionSyntax>().FirstOrDefault();
            if (method?.ContainingType.Name != "ServiceDescriptor" ||
                outer?.Expression is not MemberAccessExpressionSyntax registration ||
                !outer.ArgumentList.Span.Contains(call.Span) ||
                model.GetTypeInfo(registration.Expression).Type?.Name is not ("IServiceCollection" or "ServiceCollection") ||
                registration.Name.Identifier.ValueText is not ("Add" or "TryAdd" or "TryAddEnumerable" or "Replace")) return;
            prefix = registration.Name.Identifier.ValueText;
        }
        else if (method == null && (builder == null ||
            model.GetTypeInfo(builder.Expression).Type?.Name is not ("IServiceCollection" or "ServiceCollection"))) return;

        var generic = (builder?.Name ?? call.Expression) as GenericNameSyntax;
        INamedTypeSymbol? Named(TypeSyntax t) => model.GetTypeInfo(t).Type as INamedTypeSymbol;
        var args = call.ArgumentList.Arguments.Select(a => a.Expression).ToList();
        var types = generic != null ? generic.TypeArgumentList.Arguments.Select(Named).ToArray()
            : args.OfType<TypeOfExpressionSyntax>().Select(a => Named(a.Type)).ToArray();
        var requested = types.FirstOrDefault() ?? method?.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
        var service = hosted ? model.Compilation.GetTypeByMetadataName("Microsoft.Extensions.Hosting.IHostedService") : requested;
        if (service == null || service.TypeKind == TypeKind.Error) return;
        var key = name.Contains("Keyed", StringComparison.Ordinal)
            ? args.Where(a => a is not TypeOfExpressionSyntax).Select(a => model.GetConstantValue(a))
                  .FirstOrDefault(v => v.HasValue).Value?.ToString() ?? "(dynamic)"
            : null;
        var implementation = hosted ? requested : types.ElementAtOrDefault(1);
        var factory = args.OfType<LambdaExpressionSyntax>().FirstOrDefault();
        if (implementation == null)
        {
            var expression = factory?.Body as ExpressionSyntax ?? args.OfType<BaseObjectCreationExpressionSyntax>().FirstOrDefault();
            if (expression != null) implementation = model.GetTypeInfo(expression).Type as INamedTypeSymbol;
            else if (service.TypeKind == TypeKind.Class && !service.IsAbstract && factory == null) implementation = service;
        }
        if (implementation is { TypeKind: TypeKind.Interface or TypeKind.Error } or { IsAbstract: true })
            implementation = null;
        var via = call.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
        var conditional = hosted || prefix.StartsWith("Try", StringComparison.Ordinal) || call.Ancestors().Any(
            a => a is IfStatementSyntax or ConditionalExpressionSyntax or SwitchSectionSyntax or AnonymousFunctionExpressionSyntax);
        var guards = call.Ancestors().OfType<IfStatementSyntax>().Reverse().Select(test =>
        {
            var condition = test.Condition.ReplaceTrivia(test.Condition.DescendantTrivia(), (_, _) => default)
                .NormalizeWhitespace().ToString();
            return test.Else?.Span.Contains(call.Span) == true ? $"!({condition})" : $"({condition})";
        });
        var guard = string.Join(" && ", guards);
        var declaration = new Registration(service.ToDisplayString(), implementation?.ToDisplayString(), lifetime, key,
            call.SyntaxTree.FilePath, Line(builder?.Name ?? call.Expression), projects.Owner(call.SyntaxTree), via,
            conditional, service.IsUnboundGenericType, guard == "" ? null : guard);
        records.Add(new(service, implementation, declaration, call.Span.End));
    }

    void IndexRegistrations()
    {
        // For fluent registrations, inner invocations finish first. Only rank
        // repeated bindings inside the same source method, service and key.
        var ordered = records.OrderBy(r => r.Declaration.File, StringComparer.Ordinal).ThenBy(r => r.End).ToArray();
        var ordinal = new Dictionary<Record, int>();
        foreach (var group in ordered.GroupBy(r =>
            (r.Declaration.File, r.Declaration.Via, r.Declaration.Service, r.Declaration.Key)))
        {
            if (group.Count() < 2) continue;
            int order = 0;
            foreach (var r in group) ordinal.Add(r, ++order);
        }
        records.Clear();
        foreach (var item in ordered)
        {
            var record = ordinal.TryGetValue(item, out var order)
                ? item with { Declaration = item.Declaration with { Order = order } } : item;
            record = record with { Index = records.Count };
            records.Add(record);
            if (!registrations.TryGetValue(TypeId(record.Service), out var list)) registrations[TypeId(record.Service)] = list = [];
            list.Add(record);
        }
    }

    // Keep concrete receivers separate from method owners. An adapter may
    // inherit an implementation from a base class or a default interface body.
    sealed record ReceiverType(INamedTypeSymbol Type, INamedTypeSymbol Contract, string? Project);
    sealed record Candidate(ReceiverType Receiver, Definition Method);
    readonly HashSet<ISymbol> indexed = new(SymbolEqualityComparer.Default);
    readonly Dictionary<string, List<ReceiverType>> receivers = [];
    readonly Dictionary<string, Candidate[]> dispatchCache = [];

    static IEnumerable<INamedTypeSymbol> Hierarchy(INamedTypeSymbol? type)
    {
        for (var t = type; t != null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
            yield return t;
    }

    void IndexType(INamedTypeSymbol type, string? project)
    {
        if (type.IsStatic || type.IsAbstract || !indexed.Add(type)) return;
        foreach (var service in Hierarchy(type).Concat(type.AllInterfaces))
        {
            var id = TypeId(service);
            if (!receivers.TryGetValue(id, out var list)) receivers[id] = list = [];
            list.Add(new(type, service, project));
        }
    }

    // Work in the implementation's own compilation. Compare original member
    // identities to distinguish overloads even with constructed generic types.
    static IMethodSymbol? Implementation(ReceiverType receiver, IMethodSymbol member)
    {
        var id = member.OriginalDefinition.GetDocumentationCommentId();
        if (id == null) return null;
        if (member.ContainingType.TypeKind == TypeKind.Interface)
        {
            var slot = receiver.Contract.GetMembers(member.Name).OfType<IMethodSymbol>()
                .FirstOrDefault(m => m.OriginalDefinition.GetDocumentationCommentId() == id);
            if (slot == null || receiver.Type.FindImplementationForInterfaceMember(slot) is not IMethodSymbol implementation)
                return null;
            if (implementation.ContainingType.TypeKind == TypeKind.Interface ||
                !(implementation.IsVirtual || implementation.IsOverride || implementation.IsAbstract)) return implementation;
            // A subclass can override a virtual implementation inherited from
            // the class that originally declared the interface.
            member = implementation;
            id = implementation.OriginalDefinition.GetDocumentationCommentId();
        }
        foreach (var baseType in Hierarchy(receiver.Type))
        {
            foreach (var method in baseType.GetMembers(member.Name).OfType<IMethodSymbol>())
                for (var candidate = method; candidate != null; candidate = candidate.OverriddenMethod)
                    if (candidate.OriginalDefinition.GetDocumentationCommentId() == id &&
                        TypeId(candidate.ContainingType) == TypeId(member.ContainingType)) return method;
        }
        return null;
    }

    Candidate[] Implementations(IMethodSymbol member)
    {
        var type = TypeId(member.ContainingType);
        var key = type + "|" + member.OriginalDefinition.GetDocumentationCommentId();
        lock (dispatchCache)
        {
            if (dispatchCache.TryGetValue(key, out var cached)) return cached;
            var found = new List<Candidate>();
            foreach (var receiver in receivers.GetValueOrDefault(type) ?? [])
            {
                var method = Implementation(receiver, member);
                if (method != null && methods.TryGetValue(method.OriginalDefinition, out var def))
                    found.Add(new(receiver, def));
            }
            return dispatchCache[key] = found.ToArray();
        }
    }

    static bool Compatible(INamedTypeSymbol provided, INamedTypeSymbol requested)
    {
        if (TypeId(provided) != TypeId(requested)) return false;
        if (provided.IsUnboundGenericType || requested.IsUnboundGenericType) return true;
        for (int i = 0; i < provided.TypeArguments.Length; i++)
        {
            var a = provided.TypeArguments[i];
            var b = requested.TypeArguments[i];
            if (a is ITypeParameterSymbol || b is ITypeParameterSymbol) continue;
            if (a is INamedTypeSymbol p && b is INamedTypeSymbol q)
            {
                if (!Compatible(p, q)) return false;
            }
            else if (a.ToDisplayString() != b.ToDisplayString()) return false;
        }
        return true;
    }

    Binding Dispatch(SemanticModel model, ExpressionSyntax call, IMethodSymbol member)
    {
        var project = projects.Owner(call.SyntaxTree);
        var receiver = Receiver(call);
        var injection = receiver == null ? null : InjectionOf(model, receiver);
        var service = member.ContainingType;
        // An inherited member may be declared on a parent of the injected service.
        if (receiver != null && model.GetTypeInfo(receiver).Type is INamedTypeSymbol actual &&
            Hierarchy(actual).Concat(actual.AllInterfaces).Any(t => Compatible(t, service)))
            service = actual;
        var key = injection?.Key;
        var catalog = (registrations.GetValueOrDefault(TypeId(service)) ?? []).Where(r =>
            projects.CanSupply(project, r.Declaration.Project) && Compatible(r.Service, service)).ToArray();
        var declarations = catalog.Where(r => injection == null || r.Declaration.Key == key ||
            key != null && r.Declaration.Key != null && (key == Dynamic || r.Declaration.Key == Dynamic)).ToArray();
        var factory = FactorySources(model, receiver, project);
        var supplied = factory.Sites.Length > 0 ? factory.Sites : ConstructionSources(model, receiver, project);
        if (injection != null && declarations.Length == 0 && catalog.Length != 0 && supplied.Length == 0)
        {
            var reason = key == null ? "no unkeyed registration" : $"no registration for key {key}";
            lock (Warnings) Warnings.Add($"{call.SyntaxTree.FilePath}:{Line(call)} {service}: {reason}.");
            return new(null, reason, null, service.ToDisplayString());
        }
        var options = Implementations(member).Where(c => projects.CanSupply(project, c.Receiver.Project) &&
            Compatible(c.Receiver.Contract, member.ContainingType) &&
            (TypeId(service) == TypeId(member.ContainingType) ||
                Hierarchy(c.Receiver.Type).Concat(c.Receiver.Type.AllInterfaces).Any(t => Compatible(t, service))))
            .GroupBy(c => c.Method.Id).ToArray();
        if (factory.Complete && factory.Sites.Length != 0 &&
            factory.Sites.All(site => options.Any(g => g.Any(c => Compatible(c.Receiver.Type, site.Type)))))
            options = options.Where(g => g.Any(c => factory.Sites.Any(s => Compatible(c.Receiver.Type, s.Type)))).ToArray();
        var choices = new List<Choice>();
        foreach (var group in options)
        {
            var evidence = declarations.Where(r => r.Implementation != null &&
                group.Any(c => Compatible(c.Receiver.Type, r.Implementation) &&
                    projects.Together(c.Receiver.Project, r.Declaration.Project))).ToArray();
            var origins = supplied.Where(site => group.Any(c => Compatible(c.Receiver.Type, site.Type)))
                .Select(s => s.Origin).DistinctBy(o => (o.Site, o.Parent, o.File, o.Line, o.Implementation, o.Guard)).ToArray();
            if (origins.Length > 0 || evidence.Length > 0)
                choices.Add(new Choice(group.Key, origins.Length > 0
                    ? factory.Sites.Length > 0 ? "factory return" : "constructor argument"
                    : injection == null ? "registered candidate" : key == null ? "DI registration" : "keyed DI registration",
                    evidence.Length is > 0 and <= 4 ? evidence.Select(r => r.Declaration).ToArray() : null,
                    origins.Length > 0 ? origins : null,
                    RegistrationRefs: evidence.Length > 4 ? evidence.Select(r => r.Index).ToArray() : null));
        }
        // A regular method argument, an opaque factory or a conditional
        // registration can still supply an unregistered implementation.
        var uncertain = injection == null || declarations.Length == 0 ||
            declarations.Any(r => r.Implementation == null || r.Declaration.Conditional);
        if (choices.Count == 0 || uncertain)
            foreach (var group in options)
                if (choices.All(c => c.Target != group.Key)) choices.Add(new(group.Key, "possible implementation"));

        if (choices.Count == 0)
        {
            if (methods.TryGetValue(member.OriginalDefinition, out var direct)) return new(direct, "symbol");
            return new(null, "unresolved dispatch", null, service.ToDisplayString());
        }
        var contract = service.ToDisplayString();
        if (choices.Count > 1)
        {
            if (declarations.Length == 0 && !factory.Complete) lock (Warnings)
                Warnings.Add($"Multiple implementations of {member}. Showing all source candidates.");
            return new(null, "possible implementations", choices.ToArray(), contract);
        }
        var single = choices[0];
        return new(definitions[single.Target], single.Binding, choices.ToArray(), contract);
    }
}
