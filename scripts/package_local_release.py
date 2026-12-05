"""Собирает ZIP локального релиза из одного коммита, без рабочих данных."""
import argparse
import codecs
import hashlib
import re
import subprocess
from pathlib import Path, PurePosixPath
from zipfile import ZIP_DEFLATED, ZipFile

ROOT = Path(__file__).resolve().parents[1]
SOURCE_TEST_PATHS = ('frontend/tests', 'frontend/playwright.config.ts', 'infra/ci')
INCLUDED = (
    '.dockerignore', '.env.example', '.gitignore', 'Directory.Build.props', 'compose.yaml',
    'README.md', 'progress.md', 'frontend', 'infra', 'services', 'docs', 'scripts/start_studyflow.ps1',
    'compose.release.yaml', 'scripts/dgtu_public_archive.py', 'scripts/dgtu_archive_enrichment.py',
    'database/snapshots/dgtu-2026-11-09.named.jsonl.gz', 'database/snapshots/README.md',
    'scripts/backup_databases.py', 'scripts/verify_database_backup.py', 'scripts/restore_database.ps1',
)
EXCLUDED_SUFFIXES = {'.dump', '.sqlite', '.sqlite3', '.db', '.pfx', '.key', '.pem', '.zip'}
SCHEDULE_EXAMPLE = 'StudyFlow/frontend/public/import-examples/schedule-json-example.zip'
REQUIRED = {SCHEDULE_EXAMPLE, 'StudyFlow/docs/qa/studyflow-dgtu-2026-12-05.pdf', 'StudyFlow/compose.yaml', 'StudyFlow/.env.example', 'StudyFlow/README.md',
            'StudyFlow/frontend/package-lock.json', 'StudyFlow/services/Dockerfile',
            'StudyFlow/docs/windows-release.md', 'StudyFlow/compose.release.yaml',
            'StudyFlow/scripts/dgtu_public_archive.py', 'StudyFlow/scripts/dgtu_archive_enrichment.py', 'StudyFlow/database/snapshots/dgtu-2026-11-09.named.jsonl.gz'}
ARCHIVE_NAME = 'StudyFlow/database/snapshots/dgtu-2026-11-09.named.jsonl.gz'
ARCHIVE_SHA256 = '6ac372719849034b7a73b6c35ad95975b523092755cfec8bfd0ebf5b3f6fa9dd'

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
            subprocess.run(['git', 'archive', '--format=zip', '--prefix=StudyFlow/', sha, '--', *INCLUDED,
                            *(':(exclude)' + path for path in SOURCE_TEST_PATHS)],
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
            if not archive.read('StudyFlow/scripts/start_studyflow.ps1').startswith(codecs.BOM_UTF8):
                raise ValueError('Windows PowerShell 5.1 требует UTF-8 BOM для русского скрипта запуска')
            if hashlib.sha256(archive.read(ARCHIVE_NAME)).hexdigest() != ARCHIVE_SHA256:
                raise ValueError('Не совпадает контрольная сумма полного снимка ДГТУ')
            for name in names:
                path = PurePosixPath(name)
                allowed_snapshot_path = name in {ARCHIVE_NAME, 'StudyFlow/database/', 'StudyFlow/database/snapshots/',
                                                 'StudyFlow/database/snapshots/README.md'}
                if (any(part in {'.git', 'node_modules', 'backups'} for part in path.parts)
                    or ('database' in path.parts and not allowed_snapshot_path)
                    or any(str(path) == 'StudyFlow/' + excluded or str(path).startswith('StudyFlow/' + excluded + '/')
                           for excluded in SOURCE_TEST_PATHS)
                    or (path.suffix.lower() in EXCLUDED_SUFFIXES and name != SCHEDULE_EXAMPLE)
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
