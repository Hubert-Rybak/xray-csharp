using Microsoft.CodeAnalysis;

record Parameter(string Name, string Type)
{
    // Providers choose suitable JSON samples. The viewer need not parse C# types.
    public object? Example => Type.TrimEnd('?') switch
    {
        "bool" or "Boolean" => true,
        "string" or "String" => "",
        "int" or "long" or "short" or "byte" or "float" or "double" or "decimal" or
        "Int32" or "Int64" or "Int16" or "Byte" or "Single" or "Double" or "Decimal" => 1,
        _ => null
    };
}
record Node(string Id, string Fingerprint, string Entry, string Label, string Owner, string File,
    int Line, string Code, Parameter[] Parameters, Step[] Steps, string[] Targets, string? Symbol)
{
    public string? EntryGroup => Entry switch
    {
        "" => null,
        "UI" or "CMD" => "Desktop actions",
        "MAIN" => "Startup",
        _ => "API endpoints"
    };
}

record Step(string Kind, string Text, int Line, string? Target = null, Step[]? Yes = null,
    Step[]? No = null, object? Expr = null, Dictionary<string, object?>? Args = null,
    string? Binding = null, string? Name = null, int? Result = null);

record Definition(string Id, string Entry, string Label, string Owner, SyntaxNode Source,
    SyntaxNode? Body, Parameter[] Parameters, SemanticModel Model, IMethodSymbol? Symbol);
