"""A shared delegate wrapper must not connect unrelated service operations."""

import json
import os
from pathlib import Path
import subprocess
import tempfile

root = Path(__file__).resolve().parents[1]
with tempfile.TemporaryDirectory() as work:
    tmp = Path(work)
    subprocess.run([root / 'build.sh', tmp / 'providers'], check=True)
    provider = tmp / 'providers/xray-provider-csharp'
    src = tmp / 'app'
    src.mkdir()
    (src / 'Probe.csproj').write_text("""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
</Project>""")
    (src / 'Program.cs').write_text("""
var directory = new DirectoryService();
if (await directory.Lookup(7) != 8 || directory.Compact(4) != 8 || directory.ByName(4) != 5 ||
    directory.Reduced(6) != 7 || directory.Anonymous(2) != 3 || directory.Early(false) != 0 ||
    directory.Local(2) != 3 || directory.Forward(5) != 6) throw new Exception();

[AttributeUsage(AttributeTargets.Interface)] class ServiceContractAttribute : Attribute {}
[AttributeUsage(AttributeTargets.Method)] class OperationContractAttribute : Attribute {
    public string Name { get; set; }
}
[ServiceContract] interface ILookup {
    [OperationContract(Name = "Search")] Task<int> Lookup(int n);
    [OperationContract] Task<int> Other(int n);
}
class DirectoryService : ILookup {
    public static string LookupName => nameof(LookupName);
    public async Task<int> Lookup(int n) =>
        await Timing.Measure(async () => { await Task.Yield(); return Actions.Increment(n); });
    public Task<int> Other(int n) => Timing.Measure(() => Task.FromResult(Actions.Decrement(n)));
    public int Compact(int n) => Timing.Transform(n, x => x * 2);
    public int Forward(int n) => Timing.Transform(n, Actions.Increment);
    public int ByName(int n) => Timing.With(transform: Actions.Increment, value: n);
    public int Reduced(int n) => n.With(Actions.Increment);
    public int Anonymous(int n) => Timing.Transform(n, delegate (int value) { return Actions.Increment(value); });
    public int Early(bool run) => Timing.Guard(run, () => Actions.Increment(4));
    public int Local(int n) {
        Func<int,int> next = x => Actions.Increment(x);
        return next(n);
    }
    public void Deferred() => Timing.Keep(() => Actions.Decrement(0));
    public int Conditional(bool allowed) => Timing.If(allowed, () => Actions.Increment(10));
}
static class Actions {
    public static int Increment(int value) => value + 1;
    public static int Decrement(int value) => value - 1;
}
static class Timing {
    public static T Measure<T>(Func<T> callback) {
        try { return callback.Invoke(); } catch { throw; }
    }
    public static int Transform(int n, Func<int,int> transform) => transform(n);
    public static int With(this int value, Func<int,int> transform) => transform(value);
    public static int Guard(bool enabled, Func<int> work) {
        if (!enabled) return 0;
        return work();
    }
    public static void Keep(Func<int> unused) {}
    public static int If(bool run, Func<int> action) {
        if (run) return action();
        return 0;
    }
}
""")
    plan = tmp / 'plan'
    subprocess.run([provider, 'instrument', src, plan], check=True)
    graph = json.loads((plan / 'snapshot.json').read_text())
    nodes = {n['id']: n for n in graph['nodes']}

    def find(label):
        return next(n for n in nodes.values() if n['label'] == label)

    def downstream(node):
        queue, seen = [node['id']], set()
        for key in queue:
            if key not in seen:
                seen.add(key)
                queue.extend(nodes[key]['targets'])
        return {nodes[key]['label'] for key in seen}

    lookup = find('DirectoryService.Search')
    other = find('DirectoryService.Other')
    assert lookup['entry'] == other['entry'] == 'WCF'
    assert 'Increment' in downstream(lookup) and 'Decrement' not in downstream(lookup)
    assert 'Decrement' in downstream(other) and 'Increment' not in downstream(other)
    assert 'Decrement' not in downstream(find('Deferred'))
    assert find('get LookupName')['targets'] == []
    assert 'Increment' in downstream(find('Forward')) and 'Increment' in downstream(find('Local'))
    for label in ('ByName', 'Reduced', 'Anonymous'):
        site = next(s for s in find(label)['steps'] if 'callback' in s)
        assert site['args'] == {'value': {'path': 'n'}}, site
        assert 'Increment' in downstream(find(label))
    for label, parameter in [('Early', 'run'), ('Conditional', 'allowed')]:
        site = next(s for s in find(label)['steps'] if 'callback' in s)['callback']
        assert site['conditional'] and site['guard']
        assert site['when'] == {'path': parameter} or (
            site['when']['op'] == '!'
            and site['when']['right'] == {'op': '!', 'right': {'path': parameter}}
        )
    compact = next(s for s in find('Compact')['steps'] if 'callback' in s)
    assert compact['args']['x'] == {'path': 'n'} and compact['callback']['captures']
    callback = next(s for s in lookup['steps'] if 'callback' in s)
    assert callback['callback']['via'] == 'Timing.Measure'
    assert not callback['callback']['conditional'] and callback['callback']['captures']
    assert json.loads((plan / 'skipped.json').read_text()) == {}

    build = tmp / 'out'
    subprocess.run(
        [
            'dotnet',
            'build',
            src,
            '-c',
            'Release',
            '--artifacts-path',
            build,
            f'-p:CustomAfterMicrosoftCommonTargets={plan / "Xray.targets"}',
        ],
        check=True,
    )
    traces = tmp / 'traces'
    subprocess.run(
        ['dotnet', build / 'bin/Probe/release/Probe.dll'],
        check=True,
        env=os.environ | {'XRAY_TRACE_DIR': str(traces), 'XRAY_TRACE_CASE': 'lookup'},
    )
    subprocess.run([provider, 'observe', plan, traces, tmp / 'observed.json'], check=True)
    runtime = json.loads((tmp / 'observed.json').read_text())['runtime']
    flows = {f['entry']: f['edges'] for f in runtime['flows']}
    assert lookup['id'] in flows and other['id'] not in flows
    edges = {(e['from'], e['to']) for e in flows[lookup['id']]}
    assert (callback['target'], find('Increment')['id']) in edges
    assert (find('Measure')['id'], callback['target']) in edges
print('Caller-specific closures, method groups, local delegates and async trace checks passed')
