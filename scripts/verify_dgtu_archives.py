"""Сверить архивные копии частей с проверенными папками, не изменяя их."""
import argparse
import hashlib
import json
from pathlib import Path
import zipfile


def file_hash(path):
    digest = hashlib.sha256()
    with path.open('rb') as stream:
        while chunk := stream.read(1024 * 1024):
            digest.update(chunk)
    return digest.hexdigest()


def main():
    arguments = argparse.ArgumentParser()
    arguments.add_argument('--parts', required=True, type=Path)
    arguments.add_argument('--out', required=True, type=Path)
    args = arguments.parse_args()
    root = args.parts.resolve()
    report = json.loads((root / 'parts-report.json').read_text(encoding='utf-8'))
    checked = 0
    for part in report['parts']:
        folder = (root / part['directory']).resolve()
        archive = (root / part['archive']).resolve()
        if not folder.is_relative_to(root) or not archive.is_relative_to(root):
            raise ValueError('Путь части находится вне каталога.')
        files = {p.relative_to(folder).as_posix(): p for p in folder.rglob('*') if p.is_file()}
        with zipfile.ZipFile(archive) as zipped:
            names = zipped.namelist()
            if len(names) != len(set(names)) or set(names) != set(files):
                raise ValueError(f'Состав архива не совпадает с папкой: {archive.name}')
            for name in names:
                digest = hashlib.sha256()
                with zipped.open(name) as stream:
                    while chunk := stream.read(1024 * 1024):
                        digest.update(chunk)
                if digest.hexdigest() != file_hash(files[name]):
                    raise ValueError(f'Содержимое архива отличается: {archive.name}/{name}')
                checked += 1
    with args.out.open('x', encoding='utf-8') as output:
        json.dump({'archives': len(report['parts']), 'filesChecked': checked, 'result': 'ok'}, output, ensure_ascii=False, indent=2)
    print(json.dumps({'archives': len(report['parts']), 'filesChecked': checked, 'result': 'ok'}, ensure_ascii=False))

if __name__ == '__main__':
    main()
