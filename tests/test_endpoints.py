"""Probe top-level code and block / expression Minimal API handlers."""

import json
from pathlib import Path
import subprocess
import tempfile
import os

root = Path(__file__).resolve().parents[1]
sample = root / 'tests/MinimalApi'


def run(*cmd, **env):
    subprocess.run(cmd, check=True, env=os.environ | env)


with tempfile.TemporaryDirectory() as directory:
    tmp = Path(directory)
    run(root / 'build.sh', tmp / 'providers')
    provider = tmp / 'providers/xray-provider-csharp'
    run(provider, 'instrument', sample, tmp / 'plan')
    run(
        'dotnet',
        'build',
        sample,
        '-c',
        'Release',
        '--artifacts-path',
        tmp / 'build',
        '-p:CustomAfterMicrosoftCommonTargets=' + str(tmp / 'plan/Xray.targets'),
    )
    run(
        'dotnet',
        tmp / 'build/bin/MinimalApi/release/MinimalApi.dll',
        XRAY_TRACE_DIR=str(tmp / 'traces'),
    )
    run(provider, 'observe', tmp / 'plan', tmp / 'traces', tmp / 'observed.json')
    graph = json.loads((tmp / 'observed.json').read_text())
    observed = graph['runtime']
    assert len(observed['skipped']) == 1
    assert observed['skipped'][0]['id'] == 'M:Rules.Deferred'
    assert 'iterator' in observed['skipped'][0]['reason']
    hits = {s['id']: s['count'] for s in observed['symbols']}
    assert hits['startup:Program.cs'] == 1
    rule = 'M:Rules.Accept(System.Int32)'
    assert hits[rule] == 4
    for route in ['endpoint:GET:/eligible', 'endpoint:GET:/pending']:
        assert hits[route] == 2, hits
        assert {'from': route, 'to': rule, 'count': 2} in observed['edges']
    outcomes = [b for b in observed['branches'] if b['id'] == 'endpoint:GET:/pending']
    assert [(b['yes'], b['no']) for b in outcomes] == [(0, 2)]
    flows = {f['entry']: f for f in observed['flows']}
    for route, child, expected in [
        ('eligible', 'Positive', (2, 0)),
        ('pending', 'Negative', (0, 2)),
    ]:
        flow = flows['endpoint:GET:/' + route]
        children = [edge['to'] for edge in flow['edges'] if edge['from'] == rule]
        assert children == ['M:Rules.' + child], flow
        assert [(b['yes'], b['no']) for b in flow['branches'] if b['id'] == rule] == [expected]
print('Top-level startup, concurrent Minimal APIs and handler traces passed')
