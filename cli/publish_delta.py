#!/usr/bin/env python3
"""Generate and optionally publish an ECDSA-signed Windows delta update package."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile
import zipfile


def digest(path: Path) -> str:
    result = hashlib.sha256()
    with path.open('rb') as stream:
        for chunk in iter(lambda: stream.read(1048576), b''):
            result.update(chunk)
    return result.hexdigest()


def read_json(path: Path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def inventory(root: Path, cfg: dict, host_files: set[str]) -> dict[str, str]:
    result: dict[str, str] = {}
    allowed_dirs = set(cfg['updates']['allowedDirs'])
    allowed_files = set(cfg['updates']['allowedFiles'])
    excluded = tuple(p.lower() for p in cfg['updates'].get('excludedPrefixes', []))

    for name in sorted(host_files):
        host_path = root.parent / name
        if host_path.is_file() and not host_path.is_symlink():
            result['host/' + name] = digest(host_path)

    for path in sorted(root.rglob('*')):
        rel = path.relative_to(root)
        name = rel.as_posix()
        if not path.is_file() or path.is_symlink():
            continue
        if rel.parts[0] not in allowed_dirs and name not in allowed_files and not name.startswith('output/reports/releases/'):
            continue
        if (excluded and name.lower().startswith(excluded)) or any(
            part.startswith('.env') or part in {'.git', '.workspace-projects', '.workbuddy'} for part in rel.parts
        ):
            raise ValueError('Unexpected private path in installer: ' + name)
        result[name] = digest(path)
    return result


def resolve_payload(root: Path, rel_path: str) -> Path:
    if rel_path.startswith('host/'):
        return root.parent / rel_path[5:]
    return root / rel_path


def prepare(old: Path, new: Path, dest: Path, cfg: dict, key: Path, summary: str, details: list[str]) -> dict:
    ver_file = cfg['versionFile']
    base = read_json(old / ver_file)
    target = read_json(new / ver_file)
    if tuple(map(int, base['version'].split('.'))) >= tuple(map(int, target['version'].split('.'))):
        raise ValueError('Target version must be newer than previous version')

    host_files = set(read_json(new.parent / 'desktop-host.json').get('hostFiles', []))
    before = inventory(old, cfg, host_files)
    after = inventory(new, cfg, host_files)
    changes = [
        dict(Path=name, Before=before.get(name), After=after.get(name))
        for name in sorted(before.keys() | after.keys())
        if before.get(name) != after.get(name)
    ]

    dest.mkdir(parents=True, exist_ok=True)
    archive = dest / 'update.zip'
    with zipfile.ZipFile(archive, 'w', zipfile.ZIP_DEFLATED, compresslevel=9) as package:
        package.writestr('changes.json', json.dumps(changes))
        for change in changes:
            if change['After']:
                package.write(resolve_payload(new, change['Path']), 'files/' + change['Path'])

    offer = dict(
        From=base['version'],
        FromFingerprint=base['fingerprint'],
        Version=target['version'],
        Fingerprint=target['fingerprint'],
        Summary=summary,
        Details=details,
        Size=archive.stat().st_size,
        Sha256=digest(archive),
    )
    body = json.dumps(offer, ensure_ascii=False).encode('utf-8')
    signature = subprocess.check_output(['openssl', 'dgst', '-sha256', '-sign', str(key)], input=body)
    envelope = dict(body=base64.b64encode(body).decode(), signature=base64.b64encode(signature).decode())
    (dest / 'update.json').write_text(json.dumps(envelope), encoding='utf-8')
    return offer


def publish(dest: Path, offer: dict, cfg: dict) -> None:
    repo = cfg['updates']['repo']
    tag = f"{cfg['updates']['tagPrefix']}-x64-from-{offer['From']}"
    files = [dest / 'update.zip', dest / 'update.json']

    def gh(*args: str) -> str:
        return subprocess.check_output(['gh', 'release', *args, '--repo', repo], text=True).strip()

    tags = json.loads(gh('list', '--limit', '1000', '--json', 'tagName,isDraft'))
    existing = next((t for t in tags if t['tagName'] == tag), None)
    if existing and not existing['isDraft']:
        raise ValueError(f'Update release {tag} is already published')
    if not existing:
        gh('create', tag, '--draft', '--title', f"{cfg['appName']} Windows {offer['Version']}",
           '--notes', offer['Summary'] + '\n\n' + '\n'.join(offer['Details']))
    gh('upload', tag, *map(str, files), '--clobber')
    with tempfile.TemporaryDirectory() as check:
        gh('download', tag, '--dir', check, '-p', 'update.*')
        for path in files:
            if digest(Path(check) / path.name) != digest(path):
                raise ValueError('Uploaded data mismatch on verification download')
    gh('edit', tag, '--draft=false', '--latest=false')
    print(gh('view', tag, '--json', 'url,isDraft'))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('previous', type=Path, help='Previous Windows setup .exe')
    parser.add_argument('current', type=Path, help='New Windows setup .exe')
    parser.add_argument('--project', type=Path, default=Path.cwd(), help='Target project directory')
    parser.add_argument('--config', type=Path, default=None, help='Path to desktop-kit.json')
    parser.add_argument('--summary', default='软件更新', help='Release summary')
    parser.add_argument('--detail', action='append', default=[], help='Release detail bullet (repeatable)')
    parser.add_argument('--publish', action='store_true', help='Upload and publish to the configured GitHub repo')
    args = parser.parse_args()

    project = args.project.resolve()
    cfg = read_json((args.config or (project / 'desktop-kit.json')).resolve())
    key = Path(cfg['updates']['privateKeyPath']).expanduser()
    if not key.is_file():
        raise FileNotFoundError(f'Missing signing private key: {key}')

    with tempfile.TemporaryDirectory() as directory:
        roots = []
        for idx, installer in enumerate((args.previous, args.current)):
            folder = Path(directory) / str(idx)
            subprocess.run(['7zz', 'x', '-y', '-o' + str(folder), str(installer.resolve())],
                           check=True, stdout=subprocess.DEVNULL)
            if not (folder / 'desktop-host.json').is_file():
                raise ValueError(f'Installer missing desktop-host.json: {installer}')
            roots.append(folder / 'Workbench')

        if digest(roots[0].parent / 'Runtime/node.exe') != digest(roots[1].parent / 'Runtime/node.exe'):
            raise ValueError('Runtime/node.exe changed; distribute a full installer instead of a delta.')

        target = read_json(roots[1] / cfg['versionFile'])
        dest = project / 'output/deploy/windows/updates' / f"v{target['version']}"
        offer = prepare(*roots, dest, cfg, key, args.summary, args.detail or [args.summary])
        print(f'Prepared delta: {dest} ({offer["Size"]} bytes, sha256={offer["Sha256"]})')
        if args.publish:
            publish(dest, offer, cfg)


if __name__ == '__main__':
    main()
