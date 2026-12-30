using System.Security.Cryptography;
using System.Text;

// A source-only index. Tokenize names, comments and literals without executing
// SQL, opening a connection, or treating migration order as deployment state.
sealed class SqlIndex
{
    readonly record struct Token(string Text, int Offset, int Line, bool Name = false, bool Quoted = false)
    {
        public string Keyword => Quoted || !Name ? "" : Text.ToUpperInvariant();
    }
    sealed record Part(string Id, string Kind, string Name, string File, string? Project,
        int Line, string Code, Token[] Tokens);
    readonly record struct Reference(string Name, string Relation, int Line);
    readonly List<Part> parts = [];
    readonly Dictionary<string, List<Part>> objects = new(StringComparer.OrdinalIgnoreCase);
    public bool Empty => parts.Count == 0;

    static IEnumerable<Token> Lex(string sql)
    {
        int i = 0, line = 1;
        char Peek(int at) => at < sql.Length ? sql[at] : '\0';
        while (i < sql.Length)
        {
            int start = i, row = line;
            char ch = sql[i++];
            if (char.IsWhiteSpace(ch)) { if (ch == '\n') line++; continue; }
            if (ch == '-' && Peek(i) == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                continue;
            }
            if (ch == '/' && Peek(i) == '*')
            {
                int depth = 1;
                i++;
                while (i < sql.Length && depth > 0)
                {
                    if (sql[i] == '*' && Peek(i + 1) == '/') { i += 2; depth--; }
                    else if (sql[i] == '/' && Peek(i + 1) == '*') { i += 2; depth++; }
                    else if (sql[i++] == '\n') line++;
                }
                continue;
            }
            if (ch is '[' or '"' or '`' or '\'')
            {
                char end = ch == '[' ? ']' : ch;
                while (i < sql.Length)
                {
                    var c = sql[i++];
                    if (c == '\n') line++;
                    if (c != end) continue;
                    if (Peek(i) != end) break;
                    i++;
                }
                var identifier = ch != '\'' && i > start + 1 && sql[i - 1] == end;
                yield return new(identifier ? sql[(start + 1)..(i - 1)].Replace(new string(end, 2), end.ToString())
                    : sql[start..i], start, row, identifier, true);
            }
            else if (char.IsLetterOrDigit(ch) || ch is '_' or '$' or '#' or '@')
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$' or '#' or '@')) i++;
                yield return new(sql[start..i], start, row, true);
            }
            else yield return new(sql[start..i], start, row);
        }
    }

    static string? Name(Token[] t, int i, out int end)
    {
        end = i;
        if (i >= t.Length || !t[i].Name || t[i].Text.Length == 0 || t[i].Text[0] is '@' or '#') return null;
        string name = t[i].Text;
        end++;
        while (end + 1 < t.Length && t[end].Text == "." && t[end + 1].Name && end - i < 7)
        {
            name += "." + t[end + 1].Text;
            end += 2;
        }
        return name;
    }

    static string Last(string name) => name[(name.LastIndexOf('.') + 1)..];

    public SqlIndex(string root, string[] paths, Projects projects)
    {
        foreach (var path in paths)
        {
            var file = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            var project = projects.Owner(file);
            var text = File.ReadAllText(path);
            var tokens = Lex(text).ToArray();
            int start = 0;
            string kind = "script", name = Path.GetFileName(file);
            var sequence = new Dictionary<string, int>();
            void Emit(int end)
            {
                if (start >= end && tokens.Length > 0) return;
                int first = start == 0 ? 0 : tokens[start].Offset;
                int last = end == tokens.Length ? text.Length : tokens[end].Offset;
                var key = $"sql:{file}:{kind}:{name}";
                int position = sequence.GetValueOrDefault(key) + 1;
                sequence[key] = position;
                var id = position == 1 ? key : $"{key}#{position}";
                var part = new Part(id, kind, name, file, project, start == 0 ? 1 : tokens[start].Line,
                    text[first..last].TrimEnd(), tokens[start..end]);
                parts.Add(part);
                if (kind == "script") return;
                if (!objects.TryGetValue(Last(name), out var list)) objects[Last(name)] = list = [];
                list.Add(part);
            }
            for (int i = 0; i < tokens.Length; i++)
            {
                if (tokens[i].Keyword == "GO" && (i == 0 || tokens[i - 1].Line < tokens[i].Line) &&
                    (i + 1 == tokens.Length || tokens[i + 1].Line > tokens[i].Line))
                {
                    if (kind != "script")
                    {
                        Emit(i);
                        start = i + 1;
                        kind = "script";
                        name = Path.GetFileName(file);
                    }
                    continue;
                }
                if (tokens[i].Keyword is not ("CREATE" or "ALTER")) continue;
                int j = i + 1;
                if (j + 1 < tokens.Length && tokens[j].Keyword == "OR" && tokens[j + 1].Keyword is "ALTER" or "REPLACE")
                    j += 2;
                if (j >= tokens.Length) continue;
                var next = tokens[j].Keyword switch
                {
                    "PROCEDURE" or "PROC" => "procedure",
                    "FUNCTION" => "function",
                    "VIEW" => "view",
                    "TABLE" when tokens[i].Keyword == "CREATE" => "table",
                    "TABLE" when kind is not ("procedure" or "function" or "trigger") => "table alteration",
                    "TRIGGER" => "trigger",
                    "TYPE" => "type",
                    _ => null
                };
                if (next == null) continue;
                j++;
                if (j + 2 < tokens.Length && tokens[j].Keyword == "IF" && tokens[j + 1].Keyword == "NOT" &&
                    tokens[j + 2].Keyword == "EXISTS") j += 3;
                if (Name(tokens, j, out var end) is not { } found) continue;
                Emit(i);
                (start, name, kind) = (i, found, next);
                i = end - 1;
            }
            Emit(tokens.Length);
        }
    }

    static IEnumerable<Reference> References(Token[] t)
    {
        for (int i = 0; i < t.Length; i++)
        {
            int next = i + 1;
            if (t[i].Text.StartsWith('@') && Name(t, next, out var after) is { } tableType &&
                after < t.Length && t[after].Keyword == "READONLY")
            {
                yield return new(tableType, "Type", t[i].Line);
                continue;
            }
            if (i > 0 && t[i].Keyword == "FROM" && t[i - 1].Keyword == "DELETE") continue;
            var relation = t[i].Keyword switch
            {
                "EXEC" or "EXECUTE" or "CALL" => "Execute",
                "FROM" or "JOIN" => "Read",
                "UPDATE" or "INTO" or "MERGE" or "INSERT" or "DELETE" => "Write",
                "REFERENCES" => "Reference",
                "ALTER" or "DROP" or "TRUNCATE" when next < t.Length && t[next].Keyword == "TABLE" => "Schema change",
                _ => null
            };
            if (relation == null)
            {
                // SQL Server user-defined functions usually carry a schema.
                if (i + 3 < t.Length && t[i].Name && (i == 0 || t[i - 1].Text != ".") && t[i + 1].Text == "." &&
                    Name(t, i, out var end) is { } fn && end < t.Length && t[end].Text == "(")
                    yield return new(fn, "Function", t[i].Line);
                continue;
            }
            if (relation == "Execute" && next + 1 < t.Length && t[next].Text.StartsWith('@') &&
                t[next + 1].Text == "=") next += 2;
            if (relation == "Schema change") next++;
            if (relation == "Write" && next < t.Length && t[next].Keyword is "FROM" or "INTO") next++;
            if (Name(t, next, out _) is { } name) yield return new(name, relation, t[i].Line);
        }
    }

    IEnumerable<Step> Dependencies(IEnumerable<Reference> references, Part? part, int? line = null)
    {
        var seen = new HashSet<(string, string, int)>();
        foreach (var r in references)
        {
            if (!objects.TryGetValue(Last(r.Name), out var bucket) || !seen.Add((r.Name, r.Relation, r.Line))) continue;
            // Keep alternatives when the same object is defined in a schema
            // snapshot, historical migrations or multiple databases.
            var choices = bucket.Where(p => p != part &&
                (!r.Name.Contains('.') || !p.Name.Contains('.') ||
                 p.Name.Equals(r.Name, StringComparison.OrdinalIgnoreCase) ||
                 r.Name.EndsWith("." + p.Name, StringComparison.OrdinalIgnoreCase) ||
                 p.Name.EndsWith("." + r.Name, StringComparison.OrdinalIgnoreCase)) &&
                (r.Relation switch
                {
                    "Execute" => p.Kind == "procedure",
                    "Function" => p.Kind == "function",
                    "Type" => p.Kind == "type",
                    "Schema change" => p.Kind == "table",
                    _ => p.Kind is "table" or "table alteration" or "view" or "function"
                })).ToArray();
            if (part?.Project != null && choices.Any(c => c.Project == part.Project) && r.Name.Count(c => c == '.') < 2)
                choices = choices.Where(c => c.Project == part.Project).ToArray();
            if (choices.Length == 0) continue;
            var targets = choices.Select(p => new Choice(p.Id, "SQL name match")).ToArray();
            yield return new("call", $"{r.Relation} {r.Name}", line ?? r.Line,
                choices.Length == 1 ? choices[0].Id : null, Binding: "SQL name match", Choices: targets,
                Contract: r.Name, Dependency: "SQL " + r.Relation.ToLowerInvariant());
        }
    }

    public IEnumerable<Step> Command(string sql, int line, bool tableType)
    {
        var tokens = Lex(sql).ToArray();
        if (Name(tokens, 0, out var end) is { } name && end == tokens.Length)
            return Dependencies([new(name, tableType ? "Type" : "Execute", line)], null, line);
        return Dependencies(References(tokens), null, line);
    }

    public IEnumerable<Node> Nodes()
    {
        foreach (var p in parts)
        {
            var steps = Dependencies(References(p.Tokens), p).ToArray();
            var targets = steps.SelectMany(s => s.Choices!.Select(c => c.Target)).Distinct().ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(p.Code)));
            var owner = "SQL " + p.Kind;
            yield return new Node(p.Id, hash, "", p.Name, owner, p.File, p.Line, p.Code, [], steps, targets, null, p.Project)
            {
                Group = p.Kind switch
                {
                    "procedure" or "function" or "trigger" => "SQL routines",
                    "script" => "SQL scripts",
                    _ => "SQL objects"
                }
            };
        }
    }
}
