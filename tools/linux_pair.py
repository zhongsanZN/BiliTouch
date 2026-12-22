"""Build Linux packages from a Git snapshot without a checkout, push or upload."""
from pathlib import Path
from tempfile import TemporaryDirectory
from xml.etree import ElementTree as ET
import argparse, hashlib, json, os, re, subprocess, tarfile, zipfile
from urllib.parse import unquote

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
INPUTS = ('BiliTouch.WinUI', 'BiliTouch.Core', 'BiliTouch/Assets', 'nuget.config')
UNO = 'BiliTouch.Linux.Uno'
EXEC = {'BiliTouch', 'install.sh', 'bilitouch-run.sh'}


def git(*args):
    return subprocess.check_output(['git', '-C', REPO, *args]).decode().strip()


def export(root, sha, *paths):
    z = root / 'sources.zip'
    git('archive', '--format=zip', '-o', str(z), sha, '--', *paths)
    with zipfile.ZipFile(z) as src:
        src.extractall(root)
    z.unlink()


def check_patches(project):
    # Work only in the staging tree. Git LF vs the previous Windows CRLF checkout.
    raw = project.read_text('utf-8-sig').replace('%0D%0A', '%0A')
    project.write_text(raw, encoding='utf-8', newline='\n')
    tree = ET.fromstring(raw)
    checks = {}
    for node in tree.findall('.//WriteLinesToFile'):
        expr = node.get('Lines')
        key = re.search(r'\$\((_\w+Src)\)', expr)[1]
        name = tree.find('.//' + key).text.split('..\\', 1)[1].replace('\\', '/')
        src = project.parent.parent / name
        data = src.read_text('utf-8-sig')
        src.write_text(data, encoding='utf-8', newline='\n')
        checks[src.name] = []
        pairs = re.findall(r"\.Replace\('([^']*)',\s*'([^']*)'\)", expr)
        if not pairs or len(pairs) != expr.count('.Replace('):
            raise ValueError(f'Unsupported patch syntax: {name}')
        for a, b in pairs:
            a, b = unquote(a), unquote(b)
            hits = data.count(a)
            if hits != (4 if a == 'LoadSettingsIntoUi();' else 1):
                raise ValueError(f'Patch drift: {name} {a!r}, hits={hits}')
            data = data.replace(a, b)
            checks[src.name].append((b, hits))
    if len(checks) != 8:
        raise ValueError('Review patched source manifest')
    return checks


def verify_generated(project, checks):
    for name, rules in checks.items():
        found = list((project.parent / 'obj').rglob('uno-patched/' + name))
        if not found:
            raise ValueError('Missing generated source: ' + name)
        for file in found:
            data = re.sub(r'\s+', '', file.read_text('utf-8-sig'))
            for replacement, hits in rules:
                if data.count(re.sub(r'\s+', '', replacement)) < hits:
                    raise ValueError(f'Generated source mismatch: {name} {replacement!r}')


def package(stage, dest, arch):
    def modes(member):
        member.mode = 0o755 if member.isdir() or member.name in EXEC else 0o644
        return member
    with tarfile.open(dest, 'w:gz', compresslevel=5) as target:
        for path in sorted(stage.iterdir()):
            if path.suffix.lower() != '.pdb':
                target.add(path, arcname=path.name, filter=modes)
    with tarfile.open(dest) as t:
        for entry in EXEC:
            if t.getmember(entry).mode != 0o755:
                raise ValueError('Bad permissions: ' + entry)
        for entry in ('BiliTouch', 'libSkiaSharp.so', 'libHarfBuzzSharp.so', 'libcoreclr.so'):
            header = t.extractfile(entry).read(20)
            if header[:6] != b'\x7fELF\x02\x01' or int.from_bytes(header[18:], 'little') != {'x64':62,'arm64':183}[arch]:
                raise ValueError('Wrong ELF: ' + entry)
        for entry in ('Assets/app.png', 'Assets/Fonts/HarmonyOS_Sans_SC_Regular.ttf',
                      'Assets/Skins/StarParty/head_bg.png', 'Assets/Skins/PhantomBladeZero/HomeLogo.xaml',
                      'Assets/Skins/HonkaiStarRail/head_bg.jpg', 'Uno.Fonts.Fluent/Fonts/uno-fluentui-assets.ttf'):
            if not t.getmember(entry).size:
                raise ValueError('Empty resource: ' + entry)
        if not json.load(t.extractfile('BiliTouch.deps.json'))['runtimeTarget']['name'].endswith('/linux-' + arch):
            raise ValueError('RID mismatch')
    with dest.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument('--win', default='HEAD')
    cli.add_argument('--linux', default='HEAD')
    cli.add_argument('--arch', choices=['x64','arm64','all'], default='all')
    cli.add_argument('--check', action='store_true')
    cli.add_argument('--working', action='store_true', help='Include uncommitted project sources in an isolated temporary index')
    args = cli.parse_args()
    win, linux = [git('rev-parse', '--verify', '--end-of-options', ref+'^{commit}') for ref in (args.win,args.linux)]
    if args.working and args.win != 'HEAD':
        cli.error('--working cannot be combined with a different --win ref')
    sources = INPUTS + ((UNO,) if args.linux == 'HEAD' else ())
    if not args.working and args.win == 'HEAD' and git('status', '--porcelain', '--', *sources, 'tools/linux_pair.py', 'tools/linux-install.sh'):
        raise ValueError('Dirty project sources. Commit changes or use --working for local candidates.')
    with TemporaryDirectory(prefix='bt-pair-') as temp:
        root = Path(temp)
        source = win
        if args.working:
            env = dict(os.environ, GIT_INDEX_FILE=str(root/'snapshot.index'))
            def snapshot(*cmd):
                return subprocess.check_output(['git', '-C', REPO, *cmd], env=env).decode().strip()
            snapshot('read-tree', win)
            snapshot('add', '-A', '--', *sources)
            source = snapshot('write-tree')
        export(root, source, *INPUTS)
        if args.linux == 'HEAD':
            linux = source
        export(root, linux, UNO)
        version = ET.parse(root/'BiliTouch.WinUI/BiliTouch.WinUI.csproj').findtext('.//Version').strip()
        if not re.fullmatch(r'\d+\.\d+\.\d+(?:-[\w.-]+)?', version):
            raise ValueError('Invalid version: ' + version)
        project = root/UNO/(UNO+'.csproj')
        checks = check_patches(project)
        manifest = dict(win=win, source=source, linux=linux, version=version, patches={k:len(v) for k,v in checks.items()}, files={})
        print(manifest, flush=True)
        if args.check:
            return
        out = REPO/'artifacts'/'linux'/f'{version}-{source[:8]}-{linux[:8]}'
        out.mkdir(parents=True, exist_ok=True)
        env = os.environ.copy()
        sdk = REPO.parent/'.tools/dotnet'
        if (sdk/'dotnet.exe').exists():
            env.update(DOTNET_ROOT=str(sdk), PATH=str(sdk)+os.pathsep+env['PATH'])
        for arch in (['x64','arm64'] if args.arch=='all' else [args.arch]):
            stage = root/arch
            dotnet = sdk/'dotnet.exe' if (sdk/'dotnet.exe').exists() else 'dotnet'
            subprocess.run([dotnet,'publish',project,'-c','Release','-f','net10.0-desktop',
                            '-r','linux-'+arch,'--self-contained','true','-p:Version='+version,
                            '-o',stage,'--nologo','-v','minimal'], cwd=project.parent, env=env, check=True)
            verify_generated(project, checks)
            for name, file in [('install.sh', HERE/'linux-install.sh'), ('bilitouch-run.sh',project.parent/'Packaging/bilitouch-run.sh')]:
                (stage/name).write_text(file.read_text('utf-8-sig'), encoding='utf-8', newline='\n')
            filename = f'BiliTouch-{version}-linux-{arch}.tar.gz'
            digest = package(stage, root/filename, arch)
            manifest['files'][filename] = digest
            print(filename, digest, flush=True)
        for tool in ('linux-install.sh','linux_pair.py'):
            manifest[tool] = hashlib.sha256((HERE/tool).read_bytes()).hexdigest()
        for filename in manifest['files']:
            os.replace(root/filename, out/filename)
        (out/f'manifest-{args.arch}.json').write_text(json.dumps(manifest,indent=2),encoding='utf-8')


if __name__ == '__main__':
    main()
