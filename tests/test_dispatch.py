"""Static resolution against two independent composition roots and shared code."""

import json
from pathlib import Path
import subprocess
import tempfile

root = Path(__file__).resolve().parents[1]


def project(name, code, references=()):
    folder = source / name
    folder.mkdir(parents=True)
    links = ''.join(f'<ProjectReference Include="../{r}/{r}.csproj"/>' for r in references)
    (folder / f'{name}.csproj').write_text(
        f'<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>{links}</ItemGroup></Project>'
    )
    (folder / f'{name}.cs').write_text(code)


with tempfile.TemporaryDirectory() as path:
    tmp = Path(path)
    source = tmp / 'source'
    subprocess.run([root / 'build.sh', tmp / 'providers'], check=True)
    provider = tmp / 'providers/xray-provider-csharp'
    project(
        'Contracts',
        """
public interface IRule {
    int Apply(int value);
    int Apply(string value) => 4;
    int Limit { get; }
}
public interface IPolicy : IRule { }
public abstract class Base {
    public abstract int Eval();
    public virtual int Score() => 5;
    public int Execute() => Eval();
}
public class Shared(IRule rule) { public int Call() => rule.Apply(2); }
public interface IStore<T> { T Load(); }
""",
    )
    project(
        'A',
        """
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc;
public class Parent : Base, IPolicy {
    public override int Eval() => 1;
    public int Apply(int value) => value;
    public virtual int Limit => 5;
}
public class A1 : Parent {
    public override int Score() => base.Score() + 1;
    public override int Limit => 9;
}
public class A2 : Base, IRule {
    public override int Eval() => 2;
    int IRule.Apply(int value) => value * 2;
    public int Limit => 7;
}
public class IntStore : IStore<int> { public int Load() => 3; }
public class StringStore : IStore<string> { public string Load() => "ok"; }
public class HostA {
    private readonly IRule _rule;
    public HostA([FromKeyedServices("second")] IRule rule) { _rule = rule ?? throw new Exception(); }
    public static void Register(IServiceCollection services) {
        services.AddScoped<IRule,A1>();
        services.AddKeyedTransient<IRule,A2>("second");
        services.AddScoped<IPolicy,A1>();
        services.AddScoped<Base>(sp => new A1());
        services.AddSingleton<IStore<int>,IntStore>();
        services.AddSingleton<IStore<string>,StringStore>();
    }
    public int Keyed() => _rule.Apply(1);
    public int UnknownKey([FromKeyedServices("unknown")] IRule missing) => missing.Apply(1);
    public int InheritedProperty([FromServices] IRule other) => other.Limit;
    public int Get(IServiceProvider sp) {
        var rule = sp.GetRequiredKeyedService<IRule>("second");
        return rule.Apply(1);
    }
    public int Plain(IRule rule) => rule.Apply(1);
    public int Property(IRule rule) => rule.Limit;
    public int Default(IRule rule) => rule.Apply("text");
    public int Inherited([FromServices] IPolicy p) => p.Apply(1);
    public int Generic([FromServices] IStore<int> store) => store.Load();
}
public class Injected(IRule rule, Base plugin, [FromKeyedServices("second")] IRule other) {
    private IRule Other { get; } = other;
    public int Run() => rule.Apply(3);
    public int Alternate() => Other.Apply(3);
    public int Virtual() => plugin.Score();
}
""",
        ['Contracts'],
    )
    project(
        'B',
        """
using Microsoft.Extensions.DependencyInjection;
public class B1 : IRule {
    public int Apply(int value) => 99;
    public int Limit => 11;
}
public class HostB(IRule rule) {
    public static void Register(IServiceCollection services) => services.AddSingleton<IRule,B1>();
    public int Run() => rule.Apply(1);
}
""",
        ['Contracts'],
    )
    project(
        'C',
        """
using Microsoft.Extensions.DependencyInjection;
public interface IBackend { int Read(); }
public class Remote : IBackend { public int Read() => 5; }
public class Local : IBackend { public int Read() => 0; }
public class Plugin(IBackend backend) {
    public void Add(IServiceCollection services, bool cloud) {
        if (cloud) services.AddTransient<IBackend,Remote>();
        else services.AddSingleton<IBackend,Local>();
    }
    public int Read() => backend.Read();
}
""",
    )
    project(
        'Extensions',
        """
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
public interface IPlugin { void Execute(); }
public class Metrics : IPlugin { public void Execute() { } }
public class Auditing : IPlugin { public void Execute() { } }
public class Worker(Extensions extensions) : BackgroundService {
    protected override Task ExecuteAsync(CancellationToken token) {
        extensions.Run();
        return Task.CompletedTask;
    }
}
public class Extensions(IEnumerable<IPlugin> plugins) {
    public void Add(IServiceCollection services) {
        services.AddHostedService<Worker>();
        services.TryAddEnumerable(ServiceDescriptor.Transient<IPlugin,Metrics>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPlugin,Auditing>());
        var unused = ServiceDescriptor.Scoped<IPlugin,Metrics>();
    }

    public void Run() {
        foreach (var plugin in plugins) plugin.Execute();
    }
}
""",
    )
    # Test-only references must not merge the A and B roots. Repeated setup
    # sites should reference shared registration records instead of copying them.
    project(
        'Checks',
        """
using Microsoft.Extensions.DependencyInjection;
public class Stub : IRule {
    public int Apply(int value) => -1;
    public int Limit => 0;
}
public class Checks(IRule rule) {
    [Fact] public void Test() { Call(); }
    [Fact] public void FirstHost() { app.MapGet("/health", () => 1); }
    [Fact] public void SecondHost() { app.MapGet("/health", () => 0); }
    public int Call() => rule.Apply(2);
    public void Setup(IServiceCollection services) {
        services.AddSingleton<IRule,Stub>();
        services.AddSingleton<IRule,Stub>();
        services.AddSingleton<IRule,Stub>();
        services.AddSingleton<IRule,Stub>();
        services.AddSingleton<IRule,Stub>();
    }
}
""",
        ['A', 'B'],
    )
    project(
        'Perf',
        """
public class Trial : IRule {
    public int Apply(int value) => value;
    public int Limit => 0;
}
""",
        ['A', 'B'],
    )
    perf = source / 'Perf/Perf.csproj'
    perf.write_text(
        perf.read_text().replace(
            '<ItemGroup>', '<ItemGroup><PackageReference Include="BenchmarkDotNet" />'
        )
    )
    # A standalone test host composes the two services without using a test SDK.
    host = source / 'Tests' / 'Environment'
    host.mkdir(parents=True)
    (host / 'Host.csproj').write_text(
        '<Project><ItemGroup><ProjectReference Include="../../A/A.csproj"/>'
        '<ProjectReference Include="../../B/B.csproj"/></ItemGroup></Project>'
    )
    (host / 'Program.cs').write_text('class TestHost { public static void Main() {} }')
    product = source / 'Tests' / 'Tool'
    product.mkdir()
    (product / 'Tool.csproj').write_text(
        '<Project><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup></Project>'
    )
    (product / 'Program.cs').write_text('class Tool { public static void Main() {} }')
    output = tmp / 'graph.json'
    subprocess.run([provider, source, output], check=True)
    graph = json.loads(output.read_text())
    nodes = {(n['owner'], n['label']): n for n in graph['nodes']}
    assert nodes['TestHost', 'Main']['entryGroup'] == 'Tests'
    assert nodes['Tool', 'Main']['entryGroup'] == 'Startup'
    by_id = {n['id']: n for n in graph['nodes']}
    hosts = [n for n in by_id.values() if n['entry'] == 'GET']
    assert len(hosts) == 2 and all(n['entryGroup'] == 'Tests' for n in hosts)
    assert all(n['id'].startswith('endpoint:GET:/health@M:Checks.') for n in hosts)
    assert not any('Duplicate identity' in warning for warning in graph['warnings'])

    def targets(owner, name, *expected):
        n = nodes[owner, name]
        actual = {by_id[t]['owner'] for t in n['targets']}
        assert actual == set(expected), (owner, name, actual, n['steps'])

    targets('Extensions', 'Run', 'Metrics', 'Auditing')
    worker = nodes['Worker', 'Worker.ExecuteAsync']
    assert worker['entry'] == 'JOB' and worker['entryGroup'] == 'Background jobs'
    assert worker['targets'] == [nodes['Extensions', 'Run']['id']]
    job = next(r for r in graph['registrations'] if r['implementation'] == 'Worker')
    assert (
        job['service'] == 'Microsoft.Extensions.Hosting.IHostedService'
        and job['lifetime'] == 'Singleton'
    )
    plugins = [r for r in graph['registrations'] if r['service'] == 'IPlugin']
    assert [r['lifetime'] for r in plugins] == ['Transient', 'Singleton'], plugins
    assert all(r['conditional'] for r in plugins)
    targets('Plugin', 'Read', 'Local', 'Remote')
    registrations = [r for r in graph['registrations'] if r['service'] == 'IBackend']
    assert [r['guard'] for r in registrations] == ['(cloud)', '!(cloud)']
    assert [r['order'] for r in registrations] == [1, 2]
    targets('HostA', 'Keyed', 'A2')
    targets('HostA', 'Get', 'A2')
    targets('HostA', 'Plain', 'Parent', 'A2')
    targets('HostA', 'Property', 'Parent', 'A1', 'A2')
    targets('HostA', 'InheritedProperty', 'A1')
    targets('HostA', 'UnknownKey')
    assert 'no registration for key unknown' in nodes['HostA', 'UnknownKey']['steps'][0]['binding']
    targets('HostA', 'Inherited', 'Parent')
    targets('HostA', 'Generic', 'IntStore')
    targets('HostA', 'Default', 'IRule')
    targets('Injected', 'Run', 'Parent')
    targets('Injected', 'Alternate', 'A2')
    targets('Injected', 'Virtual', 'A1')
    targets('A1', 'Score', 'Base')
    targets('Base', 'Execute', 'Parent', 'A2')
    targets('HostB', 'Run', 'B1')
    targets('Shared', 'Call', 'Parent', 'B1')
    targets('Checks', 'Call', 'Parent', 'B1', 'Stub')
    stub = next(
        c
        for c in nodes['Checks', 'Call']['steps'][0]['choices']
        if by_id[c['target']]['owner'] == 'Stub'
    )
    assert 'registrations' not in stub and len(stub['registrationRefs']) == 5
    assert all(
        graph['registrations'][i]['implementation'] == 'Stub' for i in stub['registrationRefs']
    )
    assert (
        nodes['Injected', 'Virtual']['steps'][0]['choices'][0]['registrations'][0]['implementation']
        == 'A1'
    )
    assert nodes['HostA', 'Keyed']['steps'][0]['binding'] == 'keyed DI registration'
    assert 'target' not in nodes['HostA', 'Plain']['steps'][0]
print('Multi-host, DI, generic, explicit, inherited, virtual and overload dispatch checks passed')
