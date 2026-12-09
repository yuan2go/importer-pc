"""Wrap a verified same-source Windows medium in one self-contained native installer."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import zipfile
from release_provenance import capture as capture_provenance, installer_name, MODULE_SHORT_NAMES
from release_build import (
    INSTALLATION_CHANNELS, build_properties, frozen_export, resolve_channel, resolve_default_page,
)
from application_compatibility import APPLICATIONS

ROOT = Path(__file__).resolve().parents[1]

def verify_shared_binaries(media, binaries):
    """Keep the shell independent and verify any shared product assemblies."""
    allowed = {'Ipc.Installer.dll', 'Ipc.Platform.dll'}
    extras = {file.name for file in binaries.glob('Ipc.*.dll')} - allowed
    if extras:
        raise ValueError('Unexpected workstation assemblies in installer shell: ' + ', '.join(sorted(extras)))
    name = 'desktop/Ipc.Platform.dll'
    with zipfile.ZipFile(media) as archive:
        file = binaries / 'Ipc.Platform.dll'
        if name not in archive.namelist() or not file.is_file() or \
                hashlib.sha256(file.read_bytes()).digest() != hashlib.sha256(archive.read(name)).digest():
            raise ValueError('Installer shell and embedded workstation bytes differ: ' + name)
    return 1


def safe_name(name):
    if not name or '\\' in name or name.startswith('/') or any(ord(c) < 32 or c in '<>:"|?*' for c in name):
        raise ValueError('Unsafe installer payload path: ' + name)
    for part in name.split('/'):
        stem = part.split('.')[0].upper()
        if not part or part in ('.', '..') or part.endswith(('.', ' ')) or stem in ('CON', 'PRN', 'AUX', 'NUL') or stem in {p + str(n) for p in ('COM', 'LPT') for n in range(1, 10)}:
            raise ValueError('Unsafe installer payload path: ' + name)
    return name


def inspect_medium(path, source, test_instance=False, default_page=None):
    with zipfile.ZipFile(path) as archive:
        names = {}
        total = 0
        for entry in archive.infolist():
            if entry.orig_filename != entry.filename:
                raise ValueError('Unsafe installer payload path: ' + entry.orig_filename)
            name = safe_name(entry.filename)
            if name.casefold() in names or (entry.external_attr >> 16) & 0xF000 == 0xA000 or entry.external_attr & 0x400:
                raise ValueError('Duplicate or linked payload path: ' + name)
            names[name.casefold()] = name
            total += entry.file_size
        hashes = {}
        for line in archive.read('SHA256SUMS').decode('utf-8').splitlines():
            if len(line) < 67 or line[64:66] != '  ' or any(c not in '0123456789abcdefABCDEF' for c in line[:64]):
                raise ValueError('Invalid payload inventory')
            name = safe_name(line[66:])
            if name.casefold() in hashes or name.casefold() == 'sha256sums':
                raise ValueError('Duplicate inventory identity')
            hashes[name.casefold()] = line[:64].lower()
        if set(names) != set(hashes) | {'sha256sums'}:
            raise ValueError('Missing or unlisted payload files')
        for name, expected in hashes.items():
            with archive.open(names[name]) as stream:
                if hashlib.file_digest(stream, 'sha256').hexdigest() != expected:
                    raise ValueError('Payload hash mismatch: ' + name)
        areas = ('app', 'desktop') if any(name.startswith('app/') for name in names) else ('desktop',)
        releases = [json.loads(archive.read(area + '/application-release.json')) for area in areas]
        if any(r['SourceCommit'] != source or any(r[key] != releases[0][key] for key in ('ApplicationId', 'BusinessVersion')) for r in releases):
            raise ValueError('Installer and embedded medium must use the same frozen source')
        if releases[0]['ApplicationId'] not in APPLICATIONS or ('desktop/ipc.desktop.test.exe' if test_instance else 'desktop/ipc.desktop.exe') not in names:
            raise ValueError('Expected a complete supported Windows Application')
        if areas == ('desktop',):
            required = ('ipc.assembly.exe', 'ipc.assembly.dll', 'ipc.assembly.deps.json',
                        'ipc.assembly.runtimeconfig.json', 'coreclr.dll', 'hostfxr.dll', 'config/business.json')
            if any('desktop/' + name not in names for name in required):
                raise ValueError('Shared self-contained runtime or seed is incomplete')
            if any('vendor/hikrobot-mvid/' in name and not name.startswith('desktop/vendor/hikrobot-mvid/') for name in names):
                raise ValueError('MVID must be in the single Windows runtime directory')
            dlls = {}
            for name, digest in hashes.items():
                if not name.endswith('.dll'):
                    continue
                if digest in dlls:
                    raise ValueError(f'Duplicate DLL bytes in Windows payload: {dlls[digest]} and {name}')
                dlls[digest] = name
        if 'build-info.json' not in names or archive.getinfo(names['build-info.json']).file_size > 65536:
            raise ValueError('Expected the packaged BUILD-INFO source record')
        provenance_bytes = archive.read(names['build-info.json'])
        provenance = json.loads(provenance_bytes)
        channel = 'Test' if test_instance else 'Formal'
        if provenance.get('InstallationChannel', 'Formal') != channel:
            raise ValueError('Installer installation identity differs from the medium')
        application = releases[0]['ApplicationId']
        media_page = resolve_default_page(application, provenance.get('DefaultWorkstationPage'))
        if default_page is not None and resolve_default_page(application, default_page) != media_page:
            raise ValueError('Installer default page differs from the frozen medium')
        if (provenance.get('SourceCommit') != source or provenance.get('BusinessVersion') != releases[0]['BusinessVersion']
                or provenance.get('ApplicationId') != releases[0]['ApplicationId'] or provenance.get('Target') != 'win-x64'
                or provenance.get('BusinessModuleShortName') != MODULE_SHORT_NAMES[releases[0]['ApplicationId']]
                or not provenance.get('SourceBranch') or provenance.get('SourceBranchVerified') is not True
                or provenance.get('FrozenGitExport') is not True):
            raise ValueError('Packaged build source record differs from this release')
        for area in areas:
            if archive.read(area + '/BUILD-INFO.json') != provenance_bytes:
                raise ValueError('Packaged build source records disagree')
        with Path(path).open('rb') as stream:
            digest = hashlib.file_digest(stream, 'sha256').hexdigest()
        return dict(ApplicationId=releases[0]['ApplicationId'], SourceCommit=source, SourceBranch=provenance['SourceBranch'],
                    BusinessModuleShortName=provenance['BusinessModuleShortName'],
                    BusinessVersion=releases[0]['BusinessVersion'], Sha256=digest,
                    InstallationChannel=channel, DefaultWorkstationPage=media_page,
                    ZipBytes=Path(path).stat().st_size, UnpackedBytes=total, FileCount=len(names))


def publish_installer(source, output):
    """Publish one closed, verified file without replacing an earlier delivery."""
    output.parent.mkdir(parents=True, exist_ok=True)
    with source.open('rb') as original:
        expected = hashlib.file_digest(original, 'sha256').hexdigest()
    pending = None
    try:
        with tempfile.NamedTemporaryFile(dir=output.parent, prefix='.ipc-installer-', delete=False) as target:
            pending = Path(target.name)
            with source.open('rb') as source_file:
                shutil.copyfileobj(source_file, target)
            target.flush()
            os.fsync(target.fileno())
        with pending.open('rb') as stream:
            digest = hashlib.file_digest(stream, 'sha256').hexdigest()
        if digest != expected:
            raise ValueError('Installer delivery copy differs from the complete published EXE')
        os.link(pending, output)
        return digest
    finally:
        if pending is not None:
            pending.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--media', type=Path, required=True, help='Frozen win-x64 ZIP from package-application.py')
    parser.add_argument('--output', type=Path, required=True, help='New delivery directory, or the canonical English versioned EXE path')
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--test-instance', action='store_true', help='Alias for --channel test')
    parser.add_argument('--channel', choices=INSTALLATION_CHANNELS, help='Installation channel (default: formal)')
    parser.add_argument('--default-page', help='Expected default page (defaults to the frozen medium)')
    args = parser.parse_args()
    try:
        test_instance = resolve_channel(args.channel, args.test_instance) == 'test'
    except ValueError as error:
        parser.error(str(error))
    if subprocess.check_output(['git', 'status', '--porcelain', '--', 'src', 'scripts', 'Directory.Build.props', 'global.json'], cwd=ROOT, text=True).strip():
        raise ValueError('Commit installer, payload runtime and packaging sources first')
    source = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT, text=True).strip()
    descriptor = inspect_medium(args.media.resolve(), source, test_instance, args.default_page)
    capture_provenance(ROOT, source, descriptor['SourceBranch'], descriptor['ApplicationId'], descriptor['BusinessVersion'], 'win-x64')
    name = installer_name(descriptor['ApplicationId'], descriptor['BusinessVersion'], test_instance)
    output = args.output.resolve()
    if output.suffix.lower() == '.exe':
        if output.name != name:
            raise ValueError('Use the versioned English installer filename: ' + name)
    else:
        output = output / name
    if output.exists():
        raise ValueError('Choose a new immutable installer output')
    workspace = Path(tempfile.mkdtemp(prefix='ipc-installer-build-'))
    print('Installer build workspace: ' + str(workspace), flush=True)
    snapshot = workspace / 'source-snapshot'
    frozen_export(ROOT, source, snapshot)
    payload = workspace / 'payload.zip'; shutil.copyfile(args.media, payload)
    metadata = workspace / 'payload.json'; metadata.write_text(json.dumps(descriptor, ensure_ascii=False), encoding='utf-8')
    publish = workspace / 'publish'
    artifacts = workspace / 'intermediates'
    module = APPLICATIONS[descriptor['ApplicationId']]
    subprocess.run([args.dotnet, 'publish', 'src/Ipc.Installer/Ipc.Installer.csproj', '-c', 'Release', '-m:1', '-nr:false', '-r', 'win-x64', '--self-contained', 'true',
                    '-p:InstallerPayload=' + str(payload), '-p:InstallerDescriptor=' + str(metadata),
                    '-p:Application=' + module, '-p:NuGetLockFilePath=packages.' + descriptor['ApplicationId'] + '.win-x64.lock.json',
                    '-p:RestoreLockedMode=true', *build_properties(source, snapshot, artifacts, test_instance, descriptor['DefaultWorkstationPage']),
                    '-p:CopyOutputSymbolsToPublishDirectory=false',
                    '-p:ArtifactsPath=' + str(artifacts), '-p:InstallerBusinessVersion=' + descriptor['BusinessVersion'],
                    '-o', str(publish)], cwd=snapshot, check=True)
    shared = verify_shared_binaries(args.media, artifacts / 'bin/Ipc.Installer/release_win-x64')
    published = [file for file in publish.iterdir() if file.is_file()]
    if len(published) != 1 or published[0].name != 'Ipc.Installer.exe':
        raise ValueError('Installer is not a standalone EXE: ' + repr([p.name for p in published]))
    digest = publish_installer(published[0], output)
    print(json.dumps(dict(Installer=str(output), Sha256=digest, SourceCommit=source, Payload=descriptor,
                         SharedBinariesVerified=shared, DeliveryFiles=1, Authenticode='NOT_SIGNED', ActualWindowsInstallation='NOT_RUN'), ensure_ascii=False))


if __name__ == '__main__':
    main()
