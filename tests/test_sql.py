"""Source-level SQL dependencies, migrations, dynamic commands and probe exclusions."""

import json
from pathlib import Path
import tempfile
import subprocess

root = Path(__file__).resolve().parents[1]
with tempfile.TemporaryDirectory() as work:
    tmp = Path(work)
    subprocess.run([root / 'build.sh', tmp / 'providers'], check=True)
    provider = tmp / 'providers/xray-provider-csharp'
    src = tmp / 'demo'
    db = src / 'Database'
    db.mkdir(parents=True)
    (src / 'Demo.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk" />')
    (src / 'Repository.cs').write_text("""
class Repository {
    const string Name = "reports.GetOrders";
    void Load(dynamic connection) => connection.QueryAsync<int>(Name, commandType: CommandType.StoredProcedure);
    void Read(dynamic connection) => connection.Query("select * from [dbo].[orders] where id = @id");
    void LoadViaCommand(dynamic cmd) { cmd.CommandText = "EXEC reports.GetOrders"; }
    object Make() => new System.Data.SqlClient.SqlCommand("reports.GetOrders");
    object Table(dynamic rows) => rows.AsTableValuedParameter("[reports].[Items]");
    void Indirect(dynamic connection, string name) =>
        connection.Execute(name, commandType: CommandType.StoredProcedure);
    void Missing(dynamic connection) =>
        connection.Execute("OtherApp.Exported", commandType: CommandType.StoredProcedure);
    void Noise(dynamic logger) => logger.Write("reports.GetOrders");
}
""")
    (db / 'schema.sql').write_text("""-- CREATE PROC reports.Fake AS SELECT 1
CREATE TABLE [dbo].[Orders] (Id int);
GO
CREATE OR ALTER FUNCTION reports.ToPrice() RETURNS int AS BEGIN RETURN 1; END
GO
CREATE VIEW reports.Priced AS SELECT reports.ToPrice() AS Price FROM dbo.Orders;
GO
CREATE OR ALTER PROC [reports].[GetOrders] AS
BEGIN
/* EXEC reports.Fake */
SELECT * FROM reports.Priced;
SELECT 'EXEC Hidden';
EXEC @status = [reports].[Audit];
END
GO
CREATE PROCEDURE reports.Audit AS SELECT 1
GO
CREATE PROCEDURE other.GetOrders AS SELECT 2
""")
    (db / 'upgrade.SQL').write_text('ALTER PROCEDURE reports.GetOrders AS SELECT * FROM dbo.Orders')
    (db / 'migration.sql').write_text('UPDATE dbo.Orders SET Id = 1;')
    (db / 'hidden.sql').symlink_to(db / 'schema.sql')

    def scan(folder):
        subprocess.run([provider, folder, tmp / 'out.json'], check=True)
        return json.loads((tmp / 'out.json').read_text())

    report = scan(src)
    assert report == scan(src)
    assert report['files'] == 4 and len(report['sourceKinds']) == 2
    assert report['projects'][0]['files'] == report['files']
    nodes = {n['id']: n for n in report['nodes']}
    sql = [n for n in nodes.values() if 'group' in n]
    assert len(sql) == 8 and all(not n['entry'] for n in sql), [
        (n['file'], n['label']) for n in sql
    ]
    assert all(n['label'] != 'reports.Fake' for n in sql)

    def targets(label, file=None):
        n = next(
            n
            for n in nodes.values()
            if n['label'] == label and (file is None or n['file'].endswith(file))
        )
        return [nodes[x]['label'] for x in n['targets']]

    assert (
        targets('Load')
        == targets('LoadViaCommand')
        == targets('Make')
        == ['reports.GetOrders', 'reports.GetOrders']
    )
    assert targets('reports.GetOrders', 'schema.sql') == ['reports.Priced', 'reports.Audit']
    assert targets('reports.Priced') == ['reports.ToPrice', 'dbo.Orders']
    assert targets('Read') == targets('migration.sql') == ['dbo.Orders']
    assert targets('Indirect') == targets('Missing') == targets('Noise') == []
    assert (
        sum(s.get('dependency') == 'SQL unresolved' for n in nodes.values() for s in n['steps'])
        == 2
    )
    assert len(scan(db)['nodes']) == len(sql)
    plan = tmp / 'plan'
    subprocess.run([provider, 'instrument', src, plan], check=True)
    assert report == json.loads((plan / 'snapshot.json').read_text())
    skip = json.loads((plan / 'skipped.json').read_text())
    assert len(skip) == len(sql) and all('C# probe' in message for message in skip.values())
    (db / 'migration.sql').write_text('UPDATE dbo.Orders SET Id = 2;')
    changed = scan(src)
    assert [
        n['label'] for n in changed['nodes'] if nodes[n['id']]['fingerprint'] != n['fingerprint']
    ] == ['migration.sql']
    (db / 'patch.sql').write_text("""ALTER TABLE dbo.Orders ADD Owner int;
GO
CREATE TYPE reports.Items AS TABLE (Id int);
GO
CREATE PROCEDURE reports.Import @rows reports.Items READONLY AS SELECT Id FROM @rows;
""")
    nodes = {n['id']: n for n in scan(src)['nodes']}
    assert targets('Table') == targets('reports.Import') == ['reports.Items']
    assert targets('Read') == ['dbo.Orders', 'dbo.Orders']
    assert targets('dbo.Orders', 'patch.sql') == ['dbo.Orders']
print('SQL objects, alternatives, transitive calls, probe exclusions and script edits passed')
