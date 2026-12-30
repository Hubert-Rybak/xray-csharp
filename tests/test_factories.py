"""Conservative factory pruning, container keys, guards and forwarded dependencies."""

import json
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
    code = src / 'Routing.cs'
    code.write_text("""
interface IProcessor { int Run(); }
record Options(bool Rush);
record Request(Options Options);
class Standard : IProcessor { public int Run() => 5; }
class Priority : IProcessor { public int Run() => 9; }
class Other : IProcessor { public int Run() => 4; }
static class Resolver {
    public static void RegisterType<T,U>(string name) {}
    public static T Resolve<T>(string name) => default;
    public static T GetObject<T>(params object[] args) => default;
}
class Client {
    public void Register() => Resolver.RegisterType<IProcessor,Other>("key");
    public int ByKey() => Resolver.Resolve<IProcessor>("key").Run();
    public int Select(bool rush) => Pick(rush).Run();
    public int SelectRequest(Request request) => Read(request.Options).Run();
    public IProcessor Read(Options flags) => flags.Rush ? new Priority() : new Standard();
    public int Routed(bool rush) => Create(rush).Call();
    public int ViaLocal(string choice) {
        var receiver = Assign(choice);
        return receiver.Run();
    }
    public int Open(bool rush, IProcessor fallback) => Maybe(rush, fallback).Run();
    public int Ambiguous(IProcessor p) => p.Run();
    public int Escaped(bool rush, IProcessor p) {
        var processor = Pick(rush);
        if (!rush) processor = p;
        return processor.Run();
    }
    public int ThroughFactory(bool rush) => new Entry(Pick(rush)).Call();
    public IProcessor Pick(bool fast) {
        if (fast) return new Priority();
        return new Standard();
    }
    IProcessor Assign(string choice) {
        IProcessor handler;
        if (choice == "today") handler = new Standard();
        else handler = new Priority();
        return handler;
    }
    IProcessor Maybe(bool fast, IProcessor fallback) => fast ? new Priority() : fallback;
    public Entry Create(bool fast) {
        if (fast) return new Entry(new Priority());
        return new Entry(new Standard());
    }
}
class Entry(IProcessor processor) {
    public int Call() {
        var job = Resolver.GetObject<Job>(processor);
        return job.Run();
    }
}
class Job {
    readonly IProcessor processor;
    public Job(IProcessor input) { processor = input; }
    public int Run() => processor.Run();
}
""")

    def scan():
        output = tmp / 'graph.json'
        subprocess.run([provider, src, output], check=True)
        return json.loads(output.read_text())

    graph = scan()
    by_id = {n['id']: n for n in graph['nodes']}

    def dispatch(owner, label):
        node = next(n for n in graph['nodes'] if (n['owner'], n['label']) == (owner, label))
        step = next(s for s in node['steps'] if s.get('contract') == 'IProcessor')
        return {by_id[c['target']]['owner']: c for c in step.get('choices', [])}

    assert len(graph['registrations']) == 1
    assert set(dispatch('Client', 'ByKey')) == {'Other'}
    closed = dispatch('Client', 'Select')
    assert set(closed) == {'Standard', 'Priority'}, closed
    assert closed['Standard']['origins'][0]['guard'] == '!(fast)'
    assert closed['Standard']['origins'][0]['when'] == {'op': '!', 'right': {'path': 'rush'}}
    assert closed['Priority']['origins'][0]['when'] == {'path': 'rush'}
    nested = dispatch('Client', 'SelectRequest')
    assert nested['Priority']['origins'][0]['when'] == {'path': 'request.Options.Rush'}
    local = dispatch('Client', 'ViaLocal')
    assert set(local) == set(closed)
    assert local['Standard']['origins'][0]['when']['left'] == {'path': 'choice'}
    for label in ('Escaped', 'Open', 'Ambiguous'):
        assert set(dispatch('Client', label)) == {'Standard', 'Priority', 'Other'}
    assert 'when' not in dispatch('Client', 'Open')['Priority']['origins'][0]
    via_ctor = dispatch('Job', 'Run')
    assert via_ctor['Standard']['origins'][0]['via'] == 'Client.Create', via_ctor
    assert via_ctor['Priority']['origins'][0]['guard'] == '(fast)'
    assert 'origins' not in via_ctor['Other']
    routed = next(n for n in by_id.values() if n['label'] == 'Routed')
    sites = next(s for s in routed['steps'] if s.get('contract') == 'Entry')['choices'][0][
        'origins'
    ]
    for choice in ('Priority', 'Standard'):
        selected = next(o for o in sites if choice in o['components'])
        assert via_ctor[choice]['origins'][0]['parent'] == selected['site']
        assert selected['when'] == closed[choice]['origins'][0]['when']
    assert any(s.get('binding') == 'activation' for s in by_id['M:Entry.Call']['steps'])
    code.write_text('// offset\n' + code.read_text())
    assert {n['id']: n['fingerprint'] for n in scan()['nodes']} == {
        k: n['fingerprint'] for k, n in by_id.items()
    }
    code.write_text(
        code.read_text().replace(
            'if (fast) return new Priority()', 'if (!fast) return new Priority()'
        )
    )
    revised = {n['id']: n for n in scan()['nodes']}
    key = 'M:Client.Select(System.Boolean)'
    assert revised[key]['code'] == by_id[key]['code']
    assert revised[key]['fingerprint'] != by_id[key]['fingerprint']
print('Guarded factories, unknown returns, keyed locators and forwarded constructor checks passed')
