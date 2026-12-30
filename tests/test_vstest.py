"""A real xUnit test host can stop before a ProcessExit-only trace is flushed."""

import json
from pathlib import Path
import subprocess
import tempfile

root = Path(__file__).resolve().parents[1]


def run(*cmd):
    subprocess.run(cmd, check=True)


with tempfile.TemporaryDirectory() as work:
    tmp = Path(work)
    run(root / 'build.sh', tmp / 'providers')
    provider = tmp / 'providers/xray-provider-csharp'
    run(provider, 'instrument', root / 'examples', tmp / 'plan', 'Checkout tests')
    run(
        'dotnet',
        'test',
        root / 'examples/Checkout.Tests',
        '-c',
        'Release',
        '--artifacts-path',
        tmp / 'build',
        '-p:CustomAfterMicrosoftCommonTargets=' + str(tmp / 'plan/Xray.targets'),
        '-e',
        'XRAY_TRACE_CASE=order-tests',
        '-e',
        'XRAY_TRACE_DIR=' + str(tmp / 'traces'),
    )
    run(provider, 'observe', tmp / 'plan', tmp / 'traces', tmp / 'report.json')
    graph = json.loads((tmp / 'report.json').read_text())
    observed = graph['runtime']
    test = next(n for n in graph['nodes'] if n['entry'] == 'TEST')
    assert test['entryGroup'] == 'Tests' and test['label'] == 'OrderTests.Order_is_valid'
    assert observed['runs'] == 1 and observed['cases'][0]['label'] == 'order-tests'
    assert {'id': test['id'], 'count': 3} in observed['symbols']
    flow = next(f for f in observed['flows'] if f['entry'] == test['id'])
    assert any(
        e['from'] == test['id'] and 'PlaceAsync' in e['to'] and e['count'] == 3
        for e in flow['edges']
    )
    assert any('Receipts.Record' in e['to'] and e['count'] == 1 for e in flow['edges'])
print('xUnit test entry, independent process, checkpoint and evidence checks passed')
