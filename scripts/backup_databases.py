"""Резервная копия четырёх БД Docker Compose на рабочий стол, без удаления volumes."""
import argparse
from datetime import datetime, timedelta, timezone
import hashlib
import json
from pathlib import Path
import subprocess

root = Path(__file__).resolve().parents[1]
now = datetime.now(timezone.utc).astimezone(timezone(timedelta(hours=3)))
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--project-name', help='Имя существующего проекта Docker Compose')
parser.add_argument('--output', type=Path, help='Новая папка для резервной копии')
args = parser.parse_args()
output = args.output if args.output is not None else Path.home() / 'Desktop' / ('StudyFlow_Бэкап_всех_БД_' + now.strftime('%Y-%m-%d_%H-%M-%S'))
compose = ['docker', 'compose']
if args.project_name:
    compose += ['--project-name', args.project_name]
output.mkdir(mode=0o700, exist_ok=False)
files = []
for database in ['catalog', 'planning', 'published', 'identity']:
    command = compose + ['exec', '-T', database + '-db']
    data = subprocess.run(command + ['pg_dump', '-U', 'studyflow', '-d', database, '-Fc'], cwd=root, capture_output=True, check=True, timeout=300).stdout
    path = output / (database + '.dump')
    path.write_bytes(data)
    subprocess.run(command + ['pg_restore', '--list'], cwd=root, input=data, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, check=True, timeout=60)
    files.append(dict(database=database, file=path.name, bytes=len(data), sha256=hashlib.sha256(data).hexdigest(), archiveListVerified=True))
(output / 'manifest.json').write_text(json.dumps(dict(createdAt=now.isoformat(), files=files, note='Каждая БД согласована отдельно. Общая атомарная точка четырёх БД не гарантируется.'), ensure_ascii=False, indent=2), encoding='utf-8')
(output / 'README.txt').write_text('Резервная копия четырёх БД StudyFlow, формат pg_dump -Fc.\nПроверено чтение оглавления каждого архива; полное восстановление этим скриптом не проверяется.\nДля восстановления используйте pg_restore в отдельной PostgreSQL 17 и сравните данные до переключения приложения.\nIdentity содержит учётные записи и сеансы. Не публикуйте эту папку.\n.env и Docker volumes не изменены.\n', encoding='utf-8')
print(output)
