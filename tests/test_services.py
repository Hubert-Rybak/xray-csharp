"""Independent contracts, shared implementations and versioned API groups."""

import json
from pathlib import Path
import subprocess
import tempfile

root = Path(__file__).resolve().parents[1]
with tempfile.TemporaryDirectory() as work:
    tmp = Path(work)
    subprocess.run([root / 'build.sh', tmp / 'providers'], check=True)
    provider = tmp / 'providers/xray-provider-csharp'
    src = tmp / 'src'
    for proj, dep in [('Contracts', ''), ('Server', 'Contracts')]:
        folder = src / proj
        folder.mkdir(parents=True)
        reference = f'<ProjectReference Include="../{dep}/{dep}.csproj"/>' if dep else ''
        (folder / f'{proj}.csproj').write_text(
            f'<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup>{reference}</ItemGroup></Project>'
        )
    contracts = src / 'Contracts/Contracts.cs'
    contracts.write_text("""
namespace Example;
[CoreWCF.ServiceContract]
public interface ILookup {
    [CoreWCF.OperationContractAttribute(Name = "FindById", Action = "urn:find")]
    int Find(int id);
    [OperationContract(Name = "FindByText")] int Find(string key);
    void Hidden();
}
[ServiceContract] public interface IExtended : ILookup {
    [OperationContract] void Archive();
}
[System.ServiceModel.ServiceContract]
public interface ILocal { [System.ServiceModel.OperationContract] int Ping(); }
""")
    host = src / 'Server/Program.cs'
    host.write_text("""
using Example;
var app = WebApplication.Create();
app.UseServiceModel(b => {
    b.AddServiceEndpoint<Directory, ILookup>(new Binding(), "/lookup");
    b.AddServiceEndpoint<ArchiveService, IExtended>(binding: new Binding(), address: "/archive");
});
string section = "search";
var api = app.MapGroup("/api").WithTags("public");
var group = api.MapGroup($"v{{version:apiVersion}}/{section}").HasApiVersion(1);
group.MapGet("/first", () => 1);
group.MapPost("/", () => 2);
var neutral = app.MapGroup("lookup").IsApiVersionNeutral();
neutral.MapGet("/first", () => 3);
string key = "start";
key = args[0];
app.MapGroup(key).MapGet("/end", () => 0);
class Directory : ILookup {
    public virtual int Find(int id) => id;
    int ILookup.Find(string key) => key.Length;
    public void Hidden() {}
}
class ArchiveService : Directory, IExtended {
    public override int Find(int id) => id + 2;
    public void Archive() {}
}
class Local : ILocal { public int Ping() => 5; }
class Remote : System.ServiceModel.ClientBase<ILocal>, ILocal {
    public int Ping() => Channel.Ping();
}
class Unsupported : ILookup {
    public int Find(int id) => -1;
    public int Find(string key) => -1;
    public void Hidden() {}
}
class Clock {
    readonly System.Timers.Timer timer = new();
    public void Run() => timer.Elapsed += OnTick;
    void OnTick(object? sender, EventArgs e) {}
    void Other(object? sender, EventArgs e) {}
}
""")

    def scan():
        output = tmp / 'output.json'
        subprocess.run([provider, src, output], check=True)
        data = json.loads(output.read_text())
        assert len(data['warnings']) == 1 and 'dynamic route group' in data['warnings'][0], data[
            'warnings'
        ]
        return {n['id']: n for n in data['nodes']}

    nodes = scan()
    exposed = [n for n in nodes.values() if n['entry'] == 'WCF']
    assert len(exposed) == 5, [(n['label'], n['owner']) for n in exposed]
    bindings = [e for n in exposed for e in n['exposures']]
    assert len(bindings) == 6 and sum('registrationFile' in e for e in bindings) == 5
    shared = next(n for n in exposed if 'FindByText' in n['label'])
    assert {e['address'] for e in shared['exposures']} == {'/lookup', '/archive'}
    assert {e['declaredBy'] for e in shared['exposures']} == {'Example.ILookup'}
    assert {e['implementation'] for e in shared['exposures']} == {'Directory', 'ArchiveService'}
    override = next(n for n in exposed if n['label'] == 'ArchiveService.FindById')
    assert override['symbol'] == 'Find' and override['exposures'][0]['action'] == 'urn:find'
    assert all(not n['entry'] for n in nodes.values() if n['owner'] in ('Unsupported', 'Remote'))
    assert any(n['entry'] == 'JOB' and n['symbol'] == 'OnTick' for n in nodes.values())
    assert nodes['M:Clock.Other(System.Object,System.EventArgs)']['entry'] == ''
    routes = {(n['entry'], n['label']) for n in nodes.values() if n['owner'] == 'Minimal API'}
    assert routes == {
        ('GET', '/api/v{version:apiVersion}/search/first'),
        ('POST', '/api/v{version:apiVersion}/search'),
        ('GET', '/lookup/first'),
        ('GET', '/{group}/end'),
    }, routes
    host.write_text('\n' + host.read_text())
    contracts.write_text('// comment\n' + contracts.read_text())
    assert {k: v['fingerprint'] for k, v in scan().items()} == {
        k: v['fingerprint'] for k, v in nodes.items()
    }
    host.write_text(
        host.read_text().replace('"/archive"', '"/v2/archive"').replace('"search"', '"index"')
    )
    contracts.write_text(contracts.read_text().replace('FindById', 'FindByNumber'))
    revised = scan()
    assert revised[shared['id']]['fingerprint'] != shared['fingerprint']
    assert revised[override['id']]['label'] == 'ArchiveService.FindByNumber'
    assert 'endpoint:GET:/api/v{version:apiVersion}/index/first' in revised
print('Service bindings, inherited contracts, grouped routes and timer checks passed')
