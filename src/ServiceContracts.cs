using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text.Json;

sealed partial class Analyzer
{
    sealed record Operation(IMethodSymbol Method, string Name, string? Action, string File, int Line);
    sealed record Endpoint(INamedTypeSymbol Service, INamedTypeSymbol Contract,
        string? Address, string File, int Line, string? Project);

    readonly List<Endpoint> endpoints = [];
    readonly Dictionary<string, List<Operation>> contracts = [];
    readonly Dictionary<string, Exposure[]> operations = [];

    void ReplaceDefinition(Definition def)
    {
        definitions[def.Id] = def;
        if (def.Symbol != null) methods[def.Symbol.OriginalDefinition] = def;
    }

    void DiscoverContract(SemanticModel model, TypeDeclarationSyntax type, INamedTypeSymbol symbol)
    {
        foreach (var member in type.Members.OfType<MethodDeclarationSyntax>())
        {
            var operation = member.AttributeLists.SelectMany(a => a.Attributes)
                .FirstOrDefault(a => Attr(a) == "OperationContract");
            if (operation == null || model.GetDeclaredSymbol(member) is not IMethodSymbol method) continue;
            string? AttributeValue(string key) => TextValue(model, operation.ArgumentList?.Arguments
                .FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == key)?.Expression);
            var id = TypeId(symbol);
            if (!contracts.TryGetValue(id, out var list)) contracts[id] = list = [];
            list.Add(new(method, AttributeValue("Name") ?? method.Name, AttributeValue("Action"),
                member.SyntaxTree.FilePath, Line(member)));
        }
    }

    void DiscoverEndpointRegistration(SemanticModel model, InvocationExpressionSyntax call)
    {
        var name = (call.Expression as MemberAccessExpressionSyntax)?.Name ?? call.Expression as SimpleNameSyntax;
        var args = call.ArgumentList.Arguments;
        var types = name is GenericNameSyntax g
            ? g.TypeArgumentList.Arguments.ToArray()
            : args.Select(a => a.Expression).OfType<TypeOfExpressionSyntax>().Select(t => t.Type).ToArray();
        // Non-generic ServiceHost.AddServiceEndpoint(typeof(IContract), ...)
        // has no concrete service type here. Its source implementations are
        // handled as declared operations below, without claiming a host.
        if (types.Length != 2 || model.GetTypeInfo(types[0]).Type is not INamedTypeSymbol service ||
            model.GetTypeInfo(types[1]).Type is not INamedTypeSymbol contract) return;
        var address = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "address")
            ?? args.Where(a => a.Expression is not TypeOfExpressionSyntax).ElementAtOrDefault(1);
        endpoints.Add(new(service, contract, TextValue(model, address?.Expression),
            call.SyntaxTree.FilePath, Line(name ?? call.Expression), projects.Owner(call.SyntaxTree)));
    }

    void BindServiceOperations()
    {
        if (contracts.Count == 0) return;
        var bindings = new Dictionary<string, List<Exposure>>();
        var hosted = new HashSet<string>();
        void Bind(Operation operation, Candidate implementation, Endpoint? endpoint)
        {
            var contract = endpoint?.Contract ?? operation.Method.ContainingType;
            var id = implementation.Method.Id;
            if (!bindings.TryGetValue(id, out var list)) bindings[id] = list = [];
            list.Add(new(operation.Name, contract.ToDisplayString(), implementation.Receiver.Type.ToDisplayString(),
                operation.Method.ContainingType.ToDisplayString(), operation.File, operation.Line,
                endpoint?.Address, endpoint?.File, endpoint?.Line, endpoint?.Project, operation.Action));
        }
        foreach (var endpoint in endpoints)
        {
            // Use the declaring interface's slot, including base interfaces,
            // virtual overrides and explicit implementations in other projects.
            foreach (var contract in endpoint.Contract.AllInterfaces.Prepend(endpoint.Contract))
            {
                if (!contracts.TryGetValue(TypeId(contract), out var declared)) continue;
                hosted.Add(TypeId(contract));
                foreach (var operation in declared)
                {
                    var implementation = Implementations(operation.Method).FirstOrDefault(c =>
                        Compatible(c.Receiver.Type, endpoint.Service) &&
                        Compatible(c.Receiver.Contract, contract));
                    if (implementation != null) Bind(operation, implementation, endpoint);
                    else Warnings.Add($"{endpoint.File}:{endpoint.Line} cannot bind {contract}.{operation.Name} to {endpoint.Service}.");
                }
            }
        }
        // Support a contract library with an XML/external host. Keep inferred
        // declarations distinguishable from registrations in the scanned code.
        foreach (var (contract, declared) in contracts)
        {
            if (hosted.Contains(contract)) continue;
            foreach (var operation in declared)
                foreach (var candidate in Implementations(operation.Method))
                    if (!IsClientProxy(candidate.Receiver.Type) &&
                        projects.CanSupply(projects.Owner(operation.Method.DeclaringSyntaxReferences[0].SyntaxTree),
                            candidate.Receiver.Project))
                        Bind(operation, candidate, null);
        }
        foreach (var (id, items) in bindings)
        {
            var ordered = items.Distinct().OrderBy(e => e.Implementation, StringComparer.Ordinal)
                .ThenBy(e => e.Contract, StringComparer.Ordinal).ThenBy(e => e.Name, StringComparer.Ordinal)
                .ThenBy(e => e.Address, StringComparer.Ordinal).ToArray();
            operations[id] = ordered;
            var def = definitions[id];
            if (def.Entry is not ("" or "UI")) continue;
            var first = ordered[0];
            var service = first.Implementation.Split('.').Last();
            ReplaceDefinition(def with
            {
                Entry = "WCF",
                Label = $"{service}.{first.Name}" + (ordered.Length > 1 ? $" (+{ordered.Length - 1})" : "")
            });
        }
    }

    // A client proxy implements the service contract too. Inspect its base
    // syntax even when the ServiceModel package is absent from the compilation.
    static bool IsClientProxy(INamedTypeSymbol type) => Hierarchy(type).Any(t =>
        t.Name is "ClientBase" or "DuplexClientBase" &&
            (t.TypeKind == TypeKind.Error || t.ContainingNamespace.ToDisplayString() == "System.ServiceModel") ||
        t.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax { BaseList: { } list } &&
            list.Types.Any(b => b.Type switch
            {
                QualifiedNameSyntax { Right: GenericNameSyntax name } qualified =>
                    name.Identifier.ValueText is "ClientBase" or "DuplexClientBase" &&
                    qualified.Left.ToString().EndsWith("System.ServiceModel", StringComparison.Ordinal),
                GenericNameSyntax name => name.Identifier.ValueText is "ClientBase" or "DuplexClientBase",
                _ => false
            })));

    static string ExposureIdentity(Exposure[]? items) => items == null ? "" : "\0" + JsonSerializer.Serialize(
        items.Select(e => new
        {
            e.Name,
            e.Contract,
            e.Implementation,
            e.DeclaredBy,
            e.Address,
            e.Action,
            e.Project,
            Registered = e.RegistrationFile != null
        }));
}
