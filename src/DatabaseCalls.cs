using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

sealed partial class Analyzer
{
    IEnumerable<Step> SqlDependencies(SemanticModel model, ExpressionSyntax expression)
    {
        if (sql.Empty) yield break;
        ExpressionSyntax? value;
        bool explicitProcedure = false;
        bool tableType = false;
        if (expression is AssignmentExpressionSyntax set) value = set.Right;
        else
        {
            var (name, args) = expression switch
            {
                InvocationExpressionSyntax call => (ShortName(call.Expression), call.ArgumentList.Arguments),
                ObjectCreationExpressionSyntax { ArgumentList: { } argsList } creation =>
                    (creation.Type.GetLastToken().ValueText, argsList.Arguments),
                ImplicitObjectCreationExpressionSyntax creation =>
                    (model.GetTypeInfo(creation).Type?.Name ?? "", creation.ArgumentList.Arguments),
                _ => ("", default)
            };
            if (args.Count == 0) yield break;
            tableType = name == "AsTableValuedParameter";
            explicitProcedure = args.Any(a => a.Expression is MemberAccessExpressionSyntax
            { Name.Identifier.ValueText: "StoredProcedure" });
            if (!explicitProcedure && !tableType && !name.StartsWith("Query", StringComparison.Ordinal) &&
                !name.StartsWith("Execute", StringComparison.Ordinal) && !name.StartsWith("FromSql", StringComparison.Ordinal) &&
                !name.StartsWith("SqlQuery", StringComparison.Ordinal) && !name.Contains("StoredProcedure", StringComparison.Ordinal) &&
                name is not ("SqlCommand" or "NpgsqlCommand" or "MySqlCommand" or "CommandDefinition")) yield break;
            value = (args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText is "sql" or "commandText" or
                "cmdText" or "procedureName" or "storedProcedureName") ?? args[0]).Expression;
        }
        var text = TextValue(model, value);
        var found = false;
        if (!string.IsNullOrWhiteSpace(text))
            foreach (var step in sql.Command(text, Line(value), tableType))
            {
                found = true;
                yield return step;
            }
        if (!found && explicitProcedure)
            yield return new("call", text == null ? "Dynamic procedure" : "Unmatched procedure", Line(value),
                Binding: "No SQL definition matched this command in the scanned sources.", Dependency: "SQL unresolved");
    }
}
