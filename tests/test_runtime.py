"""A four-project source scan, opt-in MSBuild overlay and actual execution."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

root = Path(__file__).resolve().parents[1]
sample = root / 'examples/Checkout'


def run(*cmd, **env):
    subprocess.run(cmd, check=True, env=os.environ | env)


def reject(*cmd):
    result = subprocess.run(cmd, capture_output=True)
    assert result.returncode == 1, (cmd, result.stderr)


with tempfile.TemporaryDirectory(prefix='Xray sample ') as path:
    tmp = Path(path)
    source = tmp / 'source tree'
    shutil.copytree(sample, source, ignore=shutil.ignore_patterns('obj', 'bin'))
    # The semicolon's newline must follow the generated property's outer brace.
    # Otherwise the C# compiler sees a closing brace before the #endregion directive.
    (source / 'Host/RegionProperties.cs').write_text(
        """internal static class RegionProperties
{
    #region Values
    public static int Value => 1; // keep the directive on its own line
    #endregion
}
"""
    )
    original = {p: p.read_bytes() for p in source.rglob('*') if p.is_file()}
    tools = tmp / 'providers'
    run(root / 'build.sh', tools)
    provider = tools / 'xray-provider-csharp'
    plan = tmp / 'plan'
    run(provider, 'instrument', source, plan, 'Checkout')
    reject(provider, 'instrument', source, plan)
    reject(provider, 'instrument', source, source / 'generated')
    snapshot = plan / 'snapshot.json'
    graph = json.loads(snapshot.read_text())
    assert len(graph['projects']) == 4 and len(graph['registrations']) == 8
    assert len(next(p for p in graph['projects'] if p['name'] == 'Host')['references']) == 3
    nodes = {n['owner']: n for n in graph['nodes']}

    def symbol(owner):
        return nodes[owner]['id']

    assert nodes['RegionProperties']['label'] == 'get Value'
    service = nodes['CheckoutService']
    assert service['project'] == 'Application/Application.csproj'
    assert nodes['OrdersController']['targets'] == [symbol('CheckoutService')]
    assert set(service['targets']) == {
        symbol(n) for n in ('CardPayment', 'MemoryStore', 'MemberRule', 'VolumeRule')
    }
    payment = next(s for s in service['steps'] if s.get('target') == symbol('CardPayment'))
    registration = payment['choices'][0]['registrations'][0]
    assert registration['key'] == 'card' and registration['lifetime'] == 'Transient'
    assert registration['via'] == 'AddAdapters'
    assert any(r['openGeneric'] for r in graph['registrations'])
    assert symbol('Receipts') not in service['targets']
    artifacts = tmp / 'compiled'
    run(
        'dotnet',
        'build',
        source / 'Host',
        '-c',
        'Release',
        '--artifacts-path',
        artifacts,
        '-p:CustomAfterMicrosoftCommonTargets=' + str(plan / 'Xray.targets'),
    )
    host = artifacts / 'bin/Host/release/Host.dll'
    traces = tmp / 'traces'
    run('dotnet', host, XRAY_TRACE_DIR='')
    assert not traces.exists()
    run('dotnet', host, XRAY_TRACE_DIR=str(traces), XRAY_TRACE_CASE='all')
    output = tmp / 'observed.json'
    run(provider, 'observe', plan, traces, output)
    observed = json.loads(output.read_text())
    runtime = observed.pop('runtime')
    assert observed == graph, 'observations must never rewrite static logic'
    assert runtime['runs'] == 1
    counts = {s['id']: s['count'] for s in runtime['symbols']}
    assert counts[symbol('OrdersController')] == counts[symbol('CheckoutService')] == 3
    assert (
        counts[symbol('MemberRule')]
        == counts[symbol('VolumeRule')]
        == counts[symbol('CardPayment')]
        == 2
    )
    assert symbol('BankTransfer') not in counts
    assert counts[symbol('MemoryStore')] == 1
    assert {'from': symbol('CheckoutService'), 'to': symbol('Receipts'), 'count': 1} in runtime[
        'edges'
    ]
    assert [
        (b['yes'], b['no']) for b in runtime['branches'] if b['id'] == symbol('CheckoutService')
    ] == [(1, 2), (1, 1)]
    for rule in ('MemberRule', 'VolumeRule'):
        assert [(b['yes'], b['no']) for b in runtime['branches'] if b['id'] == symbol(rule)] == [
            (1, 1)
        ]
    raw = next(traces.glob('*.xray.json')).read_text()
    assert 'Checkout' not in raw and 'Receipt' not in raw and str(source) not in raw
    run('dotnet', host, XRAY_TRACE_DIR=str(traces), XRAY_TRACE_CASE='all')
    run(provider, 'observe', plan, traces, output)
    twice = json.loads(output.read_text())['runtime']
    assert twice['runs'] == 2 and sum(s['count'] for s in twice['symbols']) == 2 * sum(
        counts.values()
    )
    assert (
        len(twice['cases']) == 1
        and twice['cases'][0]['label'] == 'all'
        and twice['cases'][0]['runs'] == 2
    )
    run('dotnet', host, 'empty', XRAY_TRACE_DIR=str(traces), XRAY_TRACE_CASE='empty')
    run(provider, 'observe', plan, traces, output)
    partial = json.loads(output.read_text())['runtime']['cases'][1]
    assert partial['label'] == 'empty' and partial['runs'] == 1
    reached = {s['id'] for s in partial['symbols']}
    assert symbol('CheckoutService') in reached and symbol('CardPayment') not in reached
    assert symbol('Receipts') not in reached and symbol('MemoryStore') not in reached
    reject(provider, 'observe', plan, traces, snapshot)
    reject(provider, 'observe', plan, traces, traces / 'bad.xray.json')
    assert json.loads(snapshot.read_text()) == graph
    previous = output.read_bytes()
    trace = json.loads(raw)
    (traces / 'bad.xray.json').write_text(json.dumps(dict(trace, plan='wrong')))
    reject(provider, 'observe', plan, traces, output)
    for field, change in [
        ('calls', {'count': -2}),
        ('calls', {'count': 2**53 - 1}),
        ('decisions', {'decision': 99999}),
    ]:
        bad = json.loads(raw)
        bad[field][0].update(change)
        (traces / 'bad.xray.json').write_text(json.dumps(bad))
        reject(provider, 'observe', plan, traces, output)
    trace['calls'][0]['to'] = 99999
    (traces / 'bad.xray.json').write_text(json.dumps(trace))
    reject(provider, 'observe', plan, traces, output)
    assert output.read_bytes() == previous
    assert {p: p.read_bytes() for p in source.rglob('*') if p.is_file()} == original

    # A composition change should redirect the call without editing either adapter.
    service_file = source / 'Application/CheckoutService.cs'
    service_file.write_text(
        service_file.read_text().replace('Services("card")', 'Services("bank")')
    )
    stale = subprocess.run(
        [
            'dotnet',
            'build',
            source / 'Host',
            '-c',
            'Release',
            '--no-restore',
            '--artifacts-path',
            artifacts,
            '-p:CustomAfterMicrosoftCommonTargets=' + str(plan / 'Xray.targets'),
        ],
        capture_output=True,
        text=True,
    )
    assert stale.returncode != 0 and 'Xray source changed' in stale.stdout, stale.stdout
    run(provider, source, output)
    alternate = next(n for n in json.loads(output.read_text())['nodes'] if n['id'] == service['id'])
    assert (
        symbol('BankTransfer') in alternate['targets']
        and symbol('CardPayment') not in alternate['targets']
    )
    assert alternate['fingerprint'] != service['fingerprint']
    # A lifetime change alone affects the consumer fingerprint, without changing its code.
    service_file.write_bytes(original[service_file])
    adapters = source / 'Infrastructure/Adapters.cs'
    adapters.write_text(
        adapters.read_text().replace(
            'AddKeyedTransient<IPayment, CardPayment>', 'AddKeyedScoped<IPayment, CardPayment>'
        )
    )
    run(provider, source, output)
    scoped = next(n for n in json.loads(output.read_text())['nodes'] if n['id'] == service['id'])
    assert scoped['code'] == service['code'] and scoped['targets'] == service['targets']
    assert scoped['fingerprint'] != service['fingerprint']
print('Project, DI, extension, async runtime, trace isolation and stale trace checks passed')
