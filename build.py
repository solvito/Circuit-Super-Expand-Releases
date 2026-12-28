"""Build the Windows Steam installer from this checkout with Python 3.11+."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parent
BASE = ROOT / 'Payload'
INVENTORY = Path('distribution/inventory.json')
VERSION = 'Beta 1.0.0'
TITLE = 'Circuit Super Expand ' + VERSION
PROJECTS = ('TrackFormat.Tool', 'RuntimeIntegration', 'StandaloneRuntime',
            'SteamMenu', 'SteamInviteListener')


def digest(path):
    with path.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()


def run(args, cwd):
    subprocess.run(args, cwd=cwd, check=True)


def build(source, package, temp, managed, dotnet):
    artifacts = temp / 'obj'
    outputs = {}
    for project in PROJECTS:
        csproj, = (source / 'src' / project).glob('*.csproj')
        options = []
        if project == 'RuntimeIntegration':
            tracks = sorted((package / 'distribution/circuits').iterdir())
            if len(tracks) != 14:
                raise SystemExit('Expected 14 circuit folders.')
            tool = outputs['TrackFormat.Tool'] / 'CircuitSuperExpand.TrackFormat.Tool.dll'
            index = temp / 'validated-circuits.bin'
            run([dotnet, tool, 'compile-circuits', index, *tracks], source)
            options.append('-p:CircuitIndex=' + str(index))
        if project == 'StandaloneRuntime':
            options.append('-p:SteamMenu=true')
        if project != 'SteamInviteListener':
            options.append('-p:RestoreLockedMode=true')
        run([dotnet, 'build', csproj, '-c', 'Release', '--nologo',
             '--artifacts-path', artifacts, '-p:Deterministic=true',
             '-p:DebugType=None', '-p:DebugSymbols=false',
             '-p:EmbedPrivateDrivingTelemetry=false', '-p:DrivingCameraChecks=false',
             '-p:GameManagedDir=' + str(managed), *options], source)
        outputs[project] = artifacts / 'bin' / csproj.stem / 'release'
    return outputs


def producer(name):
    if name.startswith('build/track-tool/'):
        return 'TrackFormat.Tool'
    if name.startswith('build/steam-invites/'):
        return 'SteamInviteListener'
    if name.startswith('build/runtime/'):
        return 'RuntimeIntegration'
    if name.endswith('/CircuitSuperExpand.StandaloneRuntime.dll'):
        return 'StandaloneRuntime'
    if name.endswith('/CircuitSuperExpand.SteamMenu.dll'):
        return 'SteamMenu'


def package_release(args, temp):
    source = temp / 's'
    package = temp / 'p'
    shutil.copytree(ROOT / 'Source', source, ignore=shutil.ignore_patterns('bin', 'obj', '.vs'))
    for folder in ('nuget', 'bepinex'):
        shutil.copytree(BASE / 'tools' / folder, source / 'tools' / folder)
    manifest = json.loads((BASE / INVENTORY).read_bytes())
    if manifest['gameBuild'] != '14824651' or manifest['version'] != '1.0.0-beta':
        raise SystemExit('Unexpected installer inventory.')
    for row in manifest['files']:
        name = row['path']
        dest = (package / name).resolve()
        if not dest.is_relative_to(package) or not (BASE / name).resolve().is_relative_to(BASE):
            raise SystemExit('Invalid path ' + name)
        dest.parent.mkdir(parents=True, exist_ok=True)
        if not producer(name):
            shutil.copyfile(BASE / name, dest)
            if digest(dest) != row['sha256']:
                raise SystemExit('File differs from the release inventory: ' + name)
    outputs = build(source, package, temp, args.game / 'circuit-superstars_Data/Managed', args.dotnet)
    changed = []
    for row in manifest['files']:
        name = row['path']
        project = producer(name)
        if not project:
            continue
        dest = package / name
        shutil.copyfile(outputs[project] / dest.name, dest)
        actual = digest(dest)
        if actual != row['sha256']:
            changed.append(name)
            row.update(size=dest.stat().st_size, sha256=actual)
    if changed:
        print('These rebuild outputs differ from the published files:', *changed, sep='\n')
        if not args.allow_changes:
            raise SystemExit('Check the SDK, dependencies and source before packaging.')
    else:
        print('All rebuilt files match the published inventory.')
    (package / INVENTORY).write_text(json.dumps(manifest, indent=2) + '\n', encoding='utf-8', newline='\n')
    run([args.iscc, '/F' + TITLE, '/DBetaInstaller=1', '/DPayload=' + str(package),
         '/DArtifactDir=' + str(temp), '/DReleaseVersion=' + VERSION,
         '/DSteamBuild=' + manifest['gameBuild'], source / 'installer/Steam.iss'], source)
    output = ROOT / 'out'
    output.mkdir(exist_ok=True)
    final = output / (TITLE + '.exe')
    os.replace(temp / final.name, final)
    final.with_suffix('.exe.sha256').write_text(digest(final) + '  ' + final.name + '\n', encoding='ascii')
    print('Created', final)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--game', type=Path, required=True, help='Steam folder containing circuit-superstars.exe')
    parser.add_argument('--dotnet', default='dotnet', help='Full path to the .NET SDK dotnet.exe')
    parser.add_argument('--iscc', required=True, type=Path, help='Path to the Inno Setup compiler ISCC.exe')
    parser.add_argument('--allow-changes', action='store_true', help='Package a modified source build')
    args = parser.parse_args()
    args.game = args.game.resolve()
    args.iscc = args.iscc.resolve()
    if not (args.game / 'circuit-superstars_Data/Managed/Assembly-CSharp.dll').is_file():
        parser.error('Select your installed Circuit Superstars game folder.')
    if not args.iscc.is_file():
        parser.error('ISCC.exe was not found.')
    with tempfile.TemporaryDirectory(prefix='cse-', dir=ROOT) as scratch:
        package_release(args, Path(scratch))


if __name__ == '__main__':
    main()
