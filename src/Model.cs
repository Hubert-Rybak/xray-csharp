using Microsoft.CodeAnalysis;

record Parameter(string Name, string Type);
record Node(string Id, string Fingerprint, string Entry, string Label, string Owner, string File,
    int Line, string Code, Parameter[] Parameters, Step[] Steps, string[] Targets);

record Step(string Kind, string Text, int Line, string? Target = null, Step[]? Yes = null,
    Step[]? No = null, object? Expr = null, Dictionary<string, object?>? Args = null,
    string? Binding = null, string? Name = null, int? Result = null);

record Definition(string Id, string Entry, string Label, string Owner, SyntaxNode Source,
    SyntaxNode? Body, Parameter[] Parameters, SemanticModel Model, IMethodSymbol? Symbol);
