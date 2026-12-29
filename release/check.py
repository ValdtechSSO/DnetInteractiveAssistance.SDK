"""Verify the reviewed source inventory and build a deterministic source-only ZIP."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
from xml.etree import ElementTree
from zipfile import ZipFile, ZipInfo

ROOT = Path(__file__).resolve().parents[1]
INDEX = 'release/review.json'


def sha(data):
    return hashlib.sha256(data).hexdigest()


def git(*args):
    return subprocess.check_output(['git', *args], cwd=ROOT)


def sources(record):
    if (ROOT/'.git').exists():
        if git('diff', '--name-only') or git('ls-files', '--others', '--exclude-standard'):
            raise SystemExit('Unexpected unstaged or untracked changes')
        if not record and git('diff', '--cached', '--name-only'):
            raise SystemExit('Commit the reviewed inventory before verification')
        paths = git('ls-files', '-z').decode().split('\0')[:-1]
    else:
        if record:
            raise SystemExit('Record from a Git checkout only')
        paths = [p.relative_to(ROOT).as_posix() for p in ROOT.rglob('*')
                 if p.is_symlink() or not p.is_dir()]
    files = {}
    seen = set()
    for name in sorted(paths):
        path = ROOT/name
        if (path.resolve() != path or not path.is_file() or name.casefold() in seen
                or '\\' in name or name.startswith('/') or '..' in path.relative_to(ROOT).parts):
            raise SystemExit('Unexpected file or link: ' + name)
        seen.add(name.casefold())
        if name != INDEX:
            files[name] = (path.read_bytes(), 0o755 if path.stat().st_mode & 0o111 else 0o644)
    return files


def verify(record):
    files = sources(record)
    inventory = {name: [sha(data), oct(mode)] for name, (data, mode) in files.items()}
    for name, (data, _) in files.items():
        if not name.endswith('.md'):
            continue
        for link in re.findall(r'\]\(([^)]+)\)', data.decode()):
            link = link.split('#')[0]
            if not link or link.startswith(('https://', 'http://')):
                continue
            target = ((ROOT/name).parent/link).resolve().relative_to(ROOT).as_posix()
            if target not in files and target != INDEX and not any(p.startswith(target+'/') for p in files):
                raise SystemExit(f'Broken link in {name}: {link}')
    index = ROOT/INDEX
    if record:
        if index.is_symlink():
            raise SystemExit('Linked inventory')
        index.write_text(json.dumps(inventory, ensure_ascii=False, indent=2)+'\n', encoding='utf-8')
        return
    expected = json.loads(index.read_bytes())
    changed = [p for p in sorted(set(inventory) | set(expected)) if inventory.get(p) != expected.get(p)]
    if changed:
        raise SystemExit('Review changed files: '+', '.join(changed))
    files[INDEX] = (index.read_bytes(), 0o644)
    print(f'Checked {len(files)} source files')
    return files


def archive(files):
    version = ElementTree.fromstring(files['Directory.Build.props'][0]).findtext('.//Version')
    if not version or not re.fullmatch(r'[0-9][A-Za-z0-9.-]*', version):
        raise SystemExit('Unexpected version')
    output = ROOT/'artifacts'/'source'
    if output.resolve() != output:
        raise SystemExit('Linked output directory')
    output.mkdir(parents=True, exist_ok=True)
    name = f'DnetInteractiveAssistance.SDK-{version}'
    target = output/(name+'.zip')
    manifest = output/'manifest.json'
    sums = output/'SHA256SUMS'
    for f in [target, manifest, sums]:
        if f.is_symlink():
            raise SystemExit('Linked output')
    with ZipFile(target, 'w') as bundle:
        for path, (data, mode) in sorted(files.items()):
            item = ZipInfo(name+'/'+path, (2000, 1, 1, 0, 0, 0))
            item.create_system = 3
            item.external_attr = (0o100000 | mode) << 16
            bundle.writestr(item, data)
    metadata = dict(version=version, files=len(files), inventory=sha(files[INDEX][0]),
                    archive=sha(target.read_bytes()), sourceOnly=True)
    manifest.write_text(json.dumps(metadata, indent=2)+'\n')
    sums.write_text(''.join(f'{sha(p.read_bytes())}  {p.name}\n' for p in [target, manifest]))
    print(sums.read_text(), end='')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--record', action='store_true')
    mode.add_argument('--archive', action='store_true')
    options = parser.parse_args()
    result = verify(options.record)
    if options.archive:
        archive(result)
