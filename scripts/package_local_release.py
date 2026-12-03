"""Собирает ZIP локального релиза из одного коммита, без рабочих данных."""
import argparse
import hashlib
import re
import subprocess
from pathlib import Path, PurePosixPath
from zipfile import ZIP_DEFLATED, ZipFile

ROOT = Path(__file__).resolve().parents[1]
INCLUDED = (
    '.dockerignore', '.env.example', '.gitignore', 'Directory.Build.props', 'compose.yaml',
    'README.md', 'frontend', 'infra', 'services', 'docs', 'scripts/start_studyflow.ps1',
    'scripts/backup_databases.py', 'scripts/verify_database_backup.py',
)
EXCLUDED_SUFFIXES = {'.dump', '.sqlite', '.sqlite3', '.db', '.pfx', '.key', '.pem', '.zip'}
REQUIRED = {'StudyFlow/compose.yaml', 'StudyFlow/.env.example', 'StudyFlow/README.md',
            'StudyFlow/frontend/package-lock.json', 'StudyFlow/services/Dockerfile',
            'StudyFlow/docs/windows-release.md'}

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--commit', default='HEAD')
    parser.add_argument('--output-dir', type=Path, required=True)
    args = parser.parse_args()
    sha = subprocess.check_output(
        ['git', 'rev-parse', '--verify', '--end-of-options', args.commit + '^{commit}'],
        cwd=ROOT, text=True,
    ).strip()
    if not re.fullmatch(r'[0-9a-f]{40}', sha):
        raise ValueError('Некорректный идентификатор коммита')
    args.output_dir.mkdir(parents=True, exist_ok=True)
    target = (args.output_dir / f'StudyFlow-compose-{sha[:12]}.zip').resolve()
    sums = target.with_name('SHA256SUMS')
    if target.exists() or sums.exists():
        raise FileExistsError('Папка результата уже содержит комплект или контрольную сумму')
    with target.open('xb') as output:
        try:
            subprocess.run(['git', 'archive', '--format=zip', '--prefix=StudyFlow/', sha, '--', *INCLUDED],
                           cwd=ROOT, stdout=output, check=True)
        except Exception:
            output.close()
            target.unlink(missing_ok=True)
            raise
    try:
        with ZipFile(target, 'a', compression=ZIP_DEFLATED) as archive:
            names = set(archive.namelist())
            if not REQUIRED.issubset(names):
                raise ValueError('В комплекте отсутствуют обязательные файлы')
            for name in names:
                path = PurePosixPath(name)
                if (any(part in {'.git', 'node_modules', 'backups', 'database'} for part in path.parts)
                    or path.suffix.lower() in EXCLUDED_SUFFIXES
                    or (path.name.lower().startswith('.env') and path.name != '.env.example')):
                    raise ValueError('Недопустимый файл в комплекте: ' + name)
            archive.writestr('StudyFlow/RELEASE-COMMIT.txt', sha + '\n')
            if archive.testzip() is not None:
                raise ValueError('Не удалось проверить ZIP')
        sums.write_text(f'{hashlib.sha256(target.read_bytes()).hexdigest()}  {target.name}\n', encoding='ascii')
    except Exception:
        target.unlink(missing_ok=True)
        raise
    print(target)

if __name__ == '__main__':
    main()
