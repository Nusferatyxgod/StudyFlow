"""Полное восстановление бэкапа в отдельной временной PostgreSQL 17, без доступа к рабочим БД."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import time
import uuid

p = argparse.ArgumentParser(description=__doc__)
p.add_argument('folder', type=Path)
a = p.parse_args()
manifest = json.loads((a.folder / 'manifest.json').read_bytes())
expected = {f['database']: f for f in manifest['files']}
for database in ['catalog', 'planning', 'published', 'identity']:
    path = a.folder / (database + '.dump')
    if hashlib.sha256(path.read_bytes()).hexdigest() != expected[database]['sha256']:
        raise RuntimeError('Контрольная сумма не совпала: ' + database)
name = 'studyflow-backup-check-' + uuid.uuid4().hex[:12]
subprocess.run(['docker', 'run', '--rm', '--name', name, '--tmpfs', '/var/lib/postgresql/data', '-e', 'POSTGRES_USER=studyflow', '-e', 'POSTGRES_PASSWORD=temporary-verification', '-d', 'postgres:17'], check=True, capture_output=True)
try:
    for _ in range(30):
        if subprocess.run(['docker', 'exec', name, 'pg_isready', '-h', '127.0.0.1', '-U', 'studyflow'], capture_output=True).returncode == 0: break
        time.sleep(1)
    else: raise RuntimeError('Временная PostgreSQL не готова')
    verified = []
    def sql(database, query):
        return subprocess.run(['docker', 'exec', name, 'psql', '-U', 'studyflow', '-d', database, '-Atc', query], check=True, capture_output=True).stdout.decode().strip()
    for database in ['catalog', 'planning', 'published', 'identity']:
        subprocess.run(['docker', 'exec', name, 'createdb', '-U', 'studyflow', database], check=True, capture_output=True)
        subprocess.run(['docker', 'exec', '-i', name, 'pg_restore', '--exit-on-error', '-U', 'studyflow', '-d', database], input=(a.folder / (database + '.dump')).read_bytes(), check=True, capture_output=True, timeout=180)
        tables = sql(database, "SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename").splitlines()
        counts = {t: int(sql(database, 'SELECT count(*) FROM "' + t.replace('"', '""') + '"')) for t in tables}
        verified.append(dict(database=database, restored=True, sha256=expected[database]['sha256'], tables=counts))
        print(database + ': восстановление выполнено, таблиц ' + str(len(tables)))
    (a.folder / 'restore-verification.json').write_text(json.dumps(verified, ensure_ascii=False, indent=2), encoding='utf-8')
finally:
    subprocess.run(['docker', 'stop', name], check=True, capture_output=True)
