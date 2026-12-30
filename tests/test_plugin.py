"""Run without network, test frameworks, or a project in the target directory."""
import json
from pathlib import Path
import shutil
import subprocess
import tempfile

root = Path(__file__).resolve().parents[1]

with tempfile.TemporaryDirectory() as temp:
    tmp = Path(temp)
    providers = tmp/'installed providers'
    subprocess.run([root/'build.sh', providers], check=True)
    plugin = providers/'xray-provider-csharp'
    source = tmp/'source'
    shutil.copytree(root/'tests/App', source)
    for skip in ['obj', 'bin', '.hidden', 'node_modules']:
        folder = source/skip
        folder.mkdir()
        (folder/'Ignore.cs').write_text('invalid()')
    (source/'link.cs').symlink_to(source/'Program.cs')

    def scan():
        output = tmp/'out.json'
        subprocess.run([str(plugin), str(source), str(output), 'Demo'], check=True)
        return json.loads(output.read_text())

    report = scan()
    assert report['provider'] == 'csharp' and report['language'] == 'C#'
    assert report['files'] == 2 and not report['warnings']
    assert scan() == report
    nodes = {n['id']:n for n in report['nodes']}
    assert len(nodes) == len(report["nodes"]) == 17
    route = nodes['endpoint:GET:/api/v1/orders/{id}']
    assert route['targets'] == ['M:Demo.Service.Find(System.Int32)']
    assert route['steps'][0]['binding'] == 'possible implementation'
    method = nodes[nodes['endpoint:POST:/approve']['targets'][0]]
    assert method['label'] == 'Approve'
    assert method['targets'] == ['M:Demo.Rules.Accept(System.Int32)']
    assert method['steps'][0]['expr']['op'] == '>='
    assert method['steps'][0]['yes'][-1]['kind'] == 'return'
    assert nodes['M:Demo.Rules.Accept(System.Int32)']['steps'][0]['kind'] == 'branch'
    assert nodes['M:Demo.Invoice.get_IsLarge']['targets'] == ['M:Demo.Invoice.get_Amount']
    assert nodes['M:Demo.Invoice.Update(System.Int32)']['targets'] == ['M:Demo.Invoice.set_Amount(System.Int32)']
    switch = nodes['M:Demo.Invoice.Category(System.Int32)']['steps'][0]
    assert switch['text'] == 'id == 1' and switch['no'][0]['text'] == 'id == 2'
    assert nodes['M:Demo.Rules.Recurse']['targets'] == ['M:Demo.Rules.Recurse']
    get = nodes['M:Demo.PaymentsController.Get(System.Int32)']
    assert get['symbol'] == 'Get' and get['entryGroup'] == 'API endpoints'
    assert get['parameters'][0]['example'] == 1
    assert nodes['M:Demo.PaymentsController.Get(System.Int32)']['label'] == '/api/Payments/{id}'
    assert nodes['M:Demo.PaymentsController.Post(System.Int32)']['label'] == '/pay'
    assert {'MAIN','UI','CMD','GET','POST'} == {n['entry'] for n in nodes.values() if n['entry']}
    assert all(t in nodes for n in nodes.values() for t in n['targets'])
    assert all(not Path(n['file']).is_absolute() for n in nodes.values())

    logic = source/'Logic.cs'
    code = logic.read_text()
    logic.write_text('// comment\n'+code.replace('key > 50','key   >  50'))
    assert {n['id']:n['fingerprint'] for n in scan()['nodes']} == {k:v['fingerprint'] for k,v in nodes.items()}
    logic.write_text(code+'\npublic class Other : IService { public int Find(int key) => 0; }')
    ambiguous = scan()
    assert any('Multiple implementations' in w for w in ambiguous['warnings'])
    ambiguous_route = next(n for n in ambiguous['nodes'] if n['id']==route['id'])
    assert len(ambiguous_route['targets']) == 2
    assert 'target' not in ambiguous_route['steps'][0]
    assert len(ambiguous_route['steps'][0]['choices']) == 2
    logic.write_text(code+'\nclass Broken { void Missing(')
    assert any('syntax errors' in w for w in scan()['warnings'])
print('C# analysis tests passed')
