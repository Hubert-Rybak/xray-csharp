"""The Linux package must bind the same symbols without dotnet on PATH."""
import json
import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory

root = Path(__file__).resolve().parents[1]
dist = root / 'dist'
archive = 'xray-csharp-linux-x64.tar.gz'
source = root / 'examples/Checkout'

with TemporaryDirectory(prefix='Xray package ') as directory:
    work = Path(directory)
    subprocess.run(['sha256sum', '-c', archive + '.sha256'], cwd=dist, check=True)
    subprocess.run(['tar', '-xzf', dist / archive, '-C', work], check=True)

    def scan(folder, **env):
        snapshot = work / (folder + '.json')
        launcher = work / folder / 'xray-provider-csharp'
        subprocess.run([launcher, source, snapshot, 'Checkout'], check=True, env=os.environ | env)
        return json.loads(snapshot.read_text())

    subprocess.run([root / 'build.sh', work / 'sdk'], check=True)
    for folder in ('sdk', 'providers'):
        assert (work / folder / 'csharp/Xray.CSharp.LICENSE.txt').read_bytes() == (root / 'LICENSE').read_bytes()
    assert (work / 'providers/csharp/LICENSE.txt').is_file()  # Bundled runtime
    expected = scan('sdk')
    # Only the two programs used by the launcher are visible to the package.
    commands = work / 'bin'
    commands.mkdir()
    for name in ('bash', 'dirname'):
        (commands / name).symlink_to(shutil.which(name))
    actual = scan('providers', PATH=str(commands), DOTNET_ROOT=str(work / 'missing'))
    assert len(actual['projects']) == 4 and len(actual['registrations']) == 8
    assert actual == expected
print('Packaged C# provider matches the SDK scan without a system dotnet command')
