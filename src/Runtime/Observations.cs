using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

static class Observations
{
    const long MaxCount = 9007199254740991L; // JavaScript's largest exact integer.
    public static string Token(byte[] snapshot) => Convert.ToHexString(SHA256.HashData(snapshot));

    static int Index(JsonElement row, string property, int limit, int minimum = 0)
    {
        var index = row.GetProperty(property).GetInt32();
        if (index < minimum || index >= limit) throw new InvalidDataException("Invalid trace index.");
        return index;
    }

    static long Add(long value, long count)
    {
        if (count < 1 || count > MaxCount - value) throw new InvalidDataException("Invalid trace count or total.");
        return value + count;
    }

    // Keep an entry-scoped view in addition to aggregate pairs. Without it
    // calls from different routes through one shared service can be spliced.
    sealed class Flow
    {
        readonly SortedDictionary<(int From, int To), long> calls = [];
        readonly SortedDictionary<(int Symbol, int Decision), (long Yes, long No)> branches = [];

        public void Call(int from, int to, long count)
        {
            if (from != -1) calls[(from, to)] = Add(calls.GetValueOrDefault((from, to)), count);
        }

        public void Branch((int, int) pair, bool taken, long count)
        {
            var (yes, no) = branches.GetValueOrDefault(pair);
            if (taken) yes = Add(yes, count);
            else no = Add(no, count);
            if (yes > MaxCount - no) throw new InvalidDataException("Branch total is too large.");
            branches[pair] = (yes, no);
        }

        public IEnumerable<object> Edges(string[] ids) =>
            calls.Select(c => new { from = ids[c.Key.From], to = ids[c.Key.To], count = c.Value });

        public IEnumerable<object> Outcomes(string[] ids) => branches.Select(d => new
        {
            id = ids[d.Key.Symbol], decision = d.Key.Decision, yes = d.Value.Yes, no = d.Value.No
        });
    }

    sealed class Counts
    {
        public int Runs { get; private set; }
        public bool Seen(int slot) => totals.ContainsKey(slot);
        readonly Flow aggregate = new();
        readonly SortedDictionary<int, Flow> flows = [];
        readonly SortedDictionary<int, long> totals = [];

        public void Record(JsonElement data, bool[] entries, HashSet<(int, int)> valid)
        {
            Runs++;
            var observed = new HashSet<int>();
            var parents = new HashSet<int>();
            Flow? Context(JsonElement row)
            {
                var entry = Index(row, "entry", entries.Length, -1);
                if (entry == -1) return null;
                if (!entries[entry]) throw new InvalidDataException("Trace context is not an entry point.");
                parents.Add(entry);
                if (!flows.TryGetValue(entry, out var flow)) flows[entry] = flow = new();
                return flow;
            }
            foreach (var row in data.GetProperty("calls").EnumerateArray())
            {
                var from = Index(row, "from", entries.Length, -1);
                var to = Index(row, "to", entries.Length);
                var count = row.GetProperty("count").GetInt64();
                totals[to] = Add(totals.GetValueOrDefault(to), count);
                aggregate.Call(from, to, count);
                Context(row)?.Call(from, to, count);
                if (entries[to]) flows.TryAdd(to, new());
                if (from != -1) parents.Add(from);
                observed.Add(to);
            }
            foreach (var row in data.GetProperty("decisions").EnumerateArray())
            {
                var symbol = Index(row, "symbol", entries.Length);
                var pair = (symbol, row.GetProperty("decision").GetInt32());
                if (!observed.Contains(symbol) || !valid.Contains(pair)) throw new InvalidDataException("Unknown branch in trace.");
                var count = row.GetProperty("count").GetInt64();
                var taken = row.GetProperty("taken").GetBoolean();
                aggregate.Branch(pair, taken, count);
                Context(row)?.Branch(pair, taken, count);
            }
            if (observed.Count == 0 || !observed.IsSupersetOf(parents))
                throw new InvalidDataException("No calls or missing parent observations in trace.");
        }

        public object Export(string[] ids, string? label = null, IEnumerable<object>? cases = null) => new
        {
            label, runs = Runs,
            symbols = totals.Select(s => new { id = ids[s.Key], count = s.Value }),
            edges = aggregate.Edges(ids),
            branches = aggregate.Outcomes(ids),
            flows = flows.Select(f => new { entry = ids[f.Key], edges = f.Value.Edges(ids), branches = f.Value.Outcomes(ids) }),
            cases
        };
    }

    static string? ReadLabel(JsonElement data)
    {
        if (!data.TryGetProperty("testCase", out var value)) return null;
        var label = value.GetString();
        if (string.IsNullOrWhiteSpace(label)) return null;
        if (label.Length > 64 || label.Any(char.IsControl))
            throw new InvalidDataException("Test case labels must be at most 64 characters without control characters.");
        return label.Trim();
    }

    // Only the optional test label, IDs and counters cross this boundary.
    // Traces never supply code, replacement graph links or fingerprints.
    public static void Merge(string plan, string traces, string output)
    {
        var relative = Path.GetRelativePath(plan, output);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar))
            throw new InvalidDataException("Write the observed snapshot outside the instrumentation plan.");
        if (output.EndsWith(".xray.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The .xray.json extension is reserved for input traces.");
        var snapshot = File.ReadAllBytes(Path.Combine(plan, "snapshot.json"));
        var token = Token(snapshot);
        var graph = JsonNode.Parse(snapshot, documentOptions: new() { MaxDepth = 256 });
        if (graph?["version"]?.GetValue<int>() != 1 || graph["nodes"] is not JsonArray nodes || graph["runtime"] != null)
            throw new InvalidDataException("Invalid instrumentation plan.");
        var ids = nodes.Select(n => n?["id"]?.GetValue<string>() ?? throw new InvalidDataException("Missing symbol ID.")).ToArray();
        var entries = nodes.Select(n => !string.IsNullOrEmpty(n?["entry"]?.GetValue<string>())).ToArray();
        var valid = new HashSet<(int, int)>();
        void Visit(int index, JsonArray list)
        {
            foreach (var step in list)
            {
                if (step?["decision"] is JsonValue key) valid.Add((index, key.GetValue<int>()));
                if (step?["yes"] is JsonArray yes) Visit(index, yes);
                if (step?["no"] is JsonArray no) Visit(index, no);
            }
        }
        for (var i = 0; i < ids.Length; i++)
            Visit(i, nodes[i]?["steps"] as JsonArray ?? throw new InvalidDataException("Missing steps."));
        var total = new Counts();
        var cases = new SortedDictionary<string, Counts>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(traces, "*.xray.json"))
        {
            using var stream = File.OpenRead(file);
            using var doc = JsonDocument.Parse(stream);
            var data = doc.RootElement;
            if (data.GetProperty("version").GetInt32() != 1 || data.GetProperty("plan").GetString() != token)
                throw new InvalidDataException("Trace and snapshot do not match. Use one trace directory per instrumented build.");
            total.Record(data, entries, valid);
            if (ReadLabel(data) is { } label)
            {
                if (!cases.TryGetValue(label, out var group)) cases[label] = group = new();
                group.Record(data, entries, valid);
            }
        }
        if (total.Runs == 0) throw new InvalidDataException("No *.xray.json files in the trace directory.");
        var runtime = total.Export(ids, cases: cases.Count == 0 ? null : cases.Select(c => c.Value.Export(ids, c.Key)));
        var options = new JsonSerializerOptions { MaxDepth = 256, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        graph["runtime"] = JsonSerializer.SerializeToNode(runtime, options);
        var skipped = JsonSerializer.Deserialize<Dictionary<int, string>>(File.ReadAllBytes(Path.Combine(plan, "skipped.json")))
            ?? throw new InvalidDataException("Invalid probe list.");
        if (skipped.Any(p => p.Key < 0 || p.Key >= ids.Length || total.Seen(p.Key) || string.IsNullOrEmpty(p.Value)))
            throw new InvalidDataException("Probe list and trace disagree.");
        if (skipped.Count != 0)
            graph["runtime"]!["skipped"] = JsonSerializer.SerializeToNode(
                skipped.Select(s => new { id = ids[s.Key], reason = s.Value }));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(graph, options);
        var pending = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, Path.GetRandomFileName());
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write)) stream.Write(bytes);
            File.Move(pending, output, true);
        }
        finally { File.Delete(pending); }
        Console.Error.WriteLine($"Merged {total.Runs} trace(s), {cases.Count} named case(s), {ids.Length} symbols in source.");
    }
}
