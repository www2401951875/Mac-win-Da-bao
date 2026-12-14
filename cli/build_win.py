#!/usr/bin/env python3
"""Build a self-contained Windows x64 NSIS installer on macOS from desktop-kit.json."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

KIT_ROOT = Path(__file__).resolve().parents[1]


def find_dotnet() -> Path:
    candidates = []
    if os.environ.get('DOTNET_ROOT'):
        candidates.append(Path(os.environ['DOTNET_ROOT']) / 'dotnet')
    candidates.append(Path.home() / '.dotnet/dotnet')
    which = shutil.which('dotnet')
    if which:
        candidates.append(Path(which))
    for candidate in candidates:
        if candidate.is_file() and os.access(candidate, os.X_OK):
            sdks = list((candidate.parent / 'sdk').glob('8.*/Sdks/Microsoft.NET.Sdk.WindowsDesktop'))
            if sdks:
                return candidate
    raise RuntimeError(
        'Official .NET 8 SDK with Microsoft.NET.Sdk.WindowsDesktop not found. '
        'Install via https://dot.net/v1/dotnet-install.sh --channel 8.0 --install-dir ~/.dotnet'
    )


def render_nsi(template: Path, values: dict[str, str]) -> str:
    text = template.read_text(encoding='utf-8')
    for key, val in values.items():
        text = text.replace(f'{{{{{key}}}}}', val)
    return text


def write_nsh(app_dir: Path, stage: Path, keep_files: set[str]) -> None:
    files = [
        p for p in app_dir.rglob('*')
        if p.is_file() and not p.is_symlink() and '.bin' not in p.parts and p.name != '.DS_Store'
    ]
    if len({str(p).casefold() for p in files}) != len(files):
        raise ValueError('Case-insensitive filename collision detected for Windows target')

    def target(path: Path) -> str:
        rel = path.relative_to(app_dir)
        suffix = '' if rel == Path('.') else '\\' + str(rel).replace('/', '\\').replace('$', '$$')
        return '$INSTDIR' + suffix

    with (stage / 'install.nsh').open('w', encoding='utf-8-sig') as install, \
         (stage / 'uninstall.nsh').open('w', encoding='utf-8-sig') as uninstall:
        parent = None
        for path in sorted(files, key=lambda f: (str(f.parent), f.name)):
            if path.parent != parent:
                parent = path.parent
                print(f'SetOutPath "{target(parent)}"', file=install)
            keep = path.name in keep_files
            if keep:
                print('SetOverwrite off', file=install)
            rel_app = 'app/' + path.relative_to(app_dir).as_posix()
            print('File "' + rel_app.replace('$', '$$') + '"', file=install)
            if keep:
                print('SetOverwrite on', file=install)
            else:
                print(f'Delete "{target(path)}"', file=uninstall)
        for folder in sorted({p for f in files for p in f.parents if p != app_dir and app_dir in p.parents}, reverse=True):
            print(f'RMDir "{target(folder)}"', file=uninstall)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--project', type=Path, default=Path.cwd(), help='Target project directory')
    parser.add_argument('--config', type=Path, default=None, help='Path to desktop-kit.json')
    parser.add_argument('--base-installer', type=Path, required=True,
                        help='Existing Windows setup .exe providing Runtime/node.exe, wv.exe, and Windows node_modules')
    parser.add_argument('--out-dir', type=Path, default=None, help='Output directory for setup .exe')
    args = parser.parse_args()

    project = args.project.resolve()
    cfg_path = (args.config or (project / 'desktop-kit.json')).resolve()
    cfg = json.loads(cfg_path.read_text(encoding='utf-8'))

    version = json.loads((project / cfg['versionFile']).read_text(encoding='utf-8'))['version']
    pub_key_path = project / cfg['updates']['publicKeyPath']
    pub_key_pem = pub_key_path.read_text(encoding='utf-8').strip() if pub_key_path.exists() else ''

    dotnet = find_dotnet()
    dotnet_env = os.environ.copy()
    dotnet_env['DOTNET_ROOT'] = str(dotnet.parent)

    exe_name = cfg['packaging']['winExeName']
    ico_name = Path(cfg['packaging']['winIcon']).name
    out_dir = (args.out_dir or (project / 'output/deploy/windows')).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    out_file = f'{exe_name}-{version}-win-x64-Setup.exe'

    with tempfile.TemporaryDirectory() as tmp:
        stage = Path(tmp)
        old_app = stage / 'old_app'
        subprocess.run(['7zz', 'x', '-y', f'-o{old_app}', str(args.base_installer.resolve())],
                       check=True, stdout=subprocess.DEVNULL)

        wv = old_app / '$PLUGINSDIR/wv.exe'
        if not wv.is_file():
            raise FileNotFoundError('Base installer does not contain $PLUGINSDIR/wv.exe')
        shutil.move(str(wv), str(stage / 'wv.exe'))
        shutil.rmtree(old_app / '$PLUGINSDIR')

        app_dir = stage / 'app'
        subprocess.run([
            str(dotnet), 'publish', str(KIT_ROOT / 'host-win/DesktopHost.csproj'),
            '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
            '--artifacts-path', str(stage / 'artifacts'),
            '--output', str(app_dir),
            f'-p:AssemblyName={exe_name}', f'-p:Version={version}',
        ], cwd=project, env=dotnet_env, check=True)

        shutil.copy2(project / cfg['packaging']['winIcon'], app_dir / ico_name)
        splash_src = project / cfg['packaging']['splashHtml']
        if not splash_src.is_file():
            splash_src = KIT_ROOT / 'templates/splash.html'
        shutil.copy2(splash_src, app_dir / 'Splash.html')

        host_files = [
            f'{exe_name}.exe', f'{exe_name}.dll', f'{exe_name}.deps.json',
            f'{exe_name}.runtimeconfig.json', f'{exe_name}.pdb', 'Splash.html', ico_name,
        ]
        host_cfg = {
            'appName': cfg['appName'],
            'mutexName': cfg['mutexName'],
            'devUiPort': cfg['ports']['devUi'],
            'devApiPort': cfg['ports']['devApi'],
            'installedUiPort': cfg['ports']['installedUi'],
            'installedApiPort': cfg['ports']['installedApi'],
            'uiReadyPath': cfg['healthCheck']['uiReadyPath'],
            'devUiReadyPath': cfg['healthCheck']['devUiReadyPath'],
            'apiReadyPath': cfg['healthCheck']['apiReadyPath'],
            'startEntry': cfg['startCommand']['entry'],
            'startArgs': cfg['startCommand'].get('args', ['--no-open']),
            'updateRepo': cfg['updates']['repo'],
            'tagPrefix': cfg['updates']['tagPrefix'],
            'publicKeyPem': pub_key_pem,
            'hostFiles': host_files,
            'allowedDirs': cfg['updates']['allowedDirs'],
            'allowedFiles': cfg['updates']['allowedFiles'],
            'excludedPrefixes': cfg['updates'].get('excludedPrefixes', []),
            'versionFile': cfg['versionFile'],
        }
        (app_dir / 'desktop-host.json').write_text(json.dumps(host_cfg, indent=2, ensure_ascii=False), encoding='utf-8')

        shutil.move(str(old_app / 'Runtime'), str(app_dir / 'Runtime'))
        shutil.move(str(old_app / 'Workbench'), str(app_dir / 'Workbench'))

        dist_win = stage / 'dist-win'
        vite_env = os.environ.copy()
        for k, v in cfg['packaging'].get('buildEnv', {}).items():
            vite_env[k] = str(v)
        subprocess.run(['npx', 'vite', 'build', '--outDir', str(dist_win)], cwd=project, env=vite_env, check=True)

        workbench = app_dir / 'Workbench'
        shutil.rmtree(workbench / 'dist', ignore_errors=True)
        shutil.move(str(dist_win), str(workbench / 'dist'))

        for rel in cfg['packaging'].get('stagePaths', []):
            src = project / rel
            dst = workbench / rel
            if src.is_dir():
                shutil.rmtree(dst, ignore_errors=True)
                shutil.copytree(src, dst)
            elif src.is_file():
                dst.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(src, dst)

        write_nsh(app_dir, stage, set(cfg['packaging'].get('keepUserFiles', [])))
        nsi_text = render_nsi(KIT_ROOT / 'host-win/installer.nsi.tmpl', {
            'APP_NAME': cfg['appName'],
            'VERSION': version,
            'OUT_FILE': out_file,
            'MUTEX_NAME': cfg['mutexName'],
            'EXE_NAME': exe_name,
            'ICO_NAME': ico_name,
        })
        (stage / 'installer.nsi').write_text(nsi_text, encoding='utf-8')
        subprocess.run(['makensis', 'installer.nsi'], cwd=stage, check=True)

        dest_exe = out_dir / out_file
        shutil.copy2(stage / out_file, dest_exe)
        print(f'Built Windows installer: {dest_exe} ({dest_exe.stat().st_size} bytes)')


if __name__ == '__main__':
    main()
