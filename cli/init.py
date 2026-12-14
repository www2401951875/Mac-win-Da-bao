#!/usr/bin/env python3
"""Initialize desktop-release-kit in a project: config, ECDSA P-256 keypair, and public update repo."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess

KIT_ROOT = Path(__file__).resolve().parents[1]


def generate_keypair(private_key: Path, public_key: Path) -> None:
    private_key.parent.mkdir(parents=True, exist_ok=True)
    if not private_key.exists():
        subprocess.run(
            ['openssl', 'ecparam', '-name', 'prime256v1', '-genkey', '-noout', '-out', str(private_key)],
            check=True,
        )
        os.chmod(private_key, 0o600)
        print(f'Generated ECDSA private key: {private_key} (chmod 0600)')
    else:
        print(f'Reusing existing private key: {private_key}')

    public_key.parent.mkdir(parents=True, exist_ok=True)
    subprocess.run(
        ['openssl', 'ec', '-in', str(private_key), '-pubout', '-out', str(public_key)],
        check=True,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    print(f'Exported public key: {public_key}')


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--project', type=Path, default=Path.cwd(), help='Target project directory')
    parser.add_argument('--app-name', required=True, help='Application display name')
    parser.add_argument('--app-id', required=True, help='Reverse-DNS bundle identifier')
    parser.add_argument('--updates-repo', required=True, help='Public GitHub repo for signed updates (OWNER/REPO)')
    parser.add_argument('--tag-prefix', default='', help='Release tag prefix (default: lowercase app name + -win)')
    parser.add_argument('--create-repo', action='store_true', help='Create the public GitHub updates repo via gh')
    args = parser.parse_args()

    project = args.project.resolve()
    cfg_path = project / 'desktop-kit.json'
    if cfg_path.exists():
        raise FileExistsError(f'{cfg_path} already exists')

    cfg = json.loads((KIT_ROOT / 'desktop-kit.example.json').read_text(encoding='utf-8'))
    slug = ''.join(ch.lower() if ch.isalnum() else '-' for ch in args.app_name).strip('-') or 'desktop-app'
    exe_name = ''.join(ch for ch in args.app_name if ch.isalnum()) or 'DesktopApp'
    tag_prefix = args.tag_prefix or f'{slug}-win'

    cfg['appName'] = args.app_name
    cfg['appId'] = args.app_id
    cfg['mutexName'] = f'Local\\{exe_name}.Windows'
    cfg['updates']['repo'] = args.updates_repo
    cfg['updates']['tagPrefix'] = tag_prefix
    cfg['updates']['privateKeyPath'] = f'~/.config/{slug}/windows-update.pem'
    cfg['updates']['publicKeyPath'] = 'desktop-update-pub.pem'
    cfg['packaging']['winExeName'] = exe_name

    private_key = Path(cfg['updates']['privateKeyPath']).expanduser()
    public_key = project / cfg['updates']['publicKeyPath']
    generate_keypair(private_key, public_key)

    cfg_path.write_text(json.dumps(cfg, indent=2, ensure_ascii=False) + '\n', encoding='utf-8')
    print(f'Wrote config: {cfg_path}')

    if args.create_repo:
        subprocess.run(
            ['gh', 'repo', 'create', args.updates_repo, '--public',
             '--description', f'{args.app_name} signed desktop update packages (no source code)'],
            check=True,
        )


if __name__ == '__main__':
    main()
