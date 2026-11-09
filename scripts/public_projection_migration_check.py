"""Проверка миграции индекса на отдельной тестовой базе в CI."""
import json
import os
from pathlib import Path
import subprocess

if os.environ.get('GITHUB_ACTIONS') != 'true' or os.environ.get('RUN_PUBLIC_SCALE_TEST') != '1':
    raise SystemExit('Тест создаёт отдельную БД и разрешён только на отдельном runner GitHub Actions.')
compose = ['docker', 'compose', '-p', 'studyflow-scale-ci', 'exec', '-T', 'published-db']
subprocess.run(compose + ['createdb', '-U', 'studyflow', 'projection_migration_test'], check=True)
def sql(value):
    return subprocess.run(compose + ['psql', '-U', 'studyflow', '-d', 'projection_migration_test', '-v', 'ON_ERROR_STOP=1', '-At'], input=value, text=True, encoding='utf-8', capture_output=True, check=True).stdout.strip()

snapshot = {'revision': 7, 'timeZone': 'Europe/Moscow', 'groups': ['Пустая группа'], 'lessons': [{'id': 1, 'group': 'Исходная группа', 'date': '2027-01-01', 'day': '01.01.2027', 'startsAt': '09:00', 'endsAt': '10:30', 'subject': 'Предмет', 'teacher': 'Преподаватель', 'room': 'Аудитория', 'participants': [{'group': 'Исходная группа', 'subgroup': 1}, {'group': 'Исходная группа', 'subgroup': 2}, {'group': 'Вторая группа', 'subgroup': 0}]}]}
legacy = Path('services/PublishedSchedule/Migrations/001_snapshot.sql').read_text(encoding='utf-8')
sql(legacy + "\nINSERT INTO public_snapshot(singleton,revision,checksum,payload) VALUES (true,7,'legacy',$snapshot$" + json.dumps(snapshot, ensure_ascii=False) + "$snapshot$::jsonb);")
migration = Path('services/PublishedSchedule/Migrations/002_public_search.sql').read_text(encoding='utf-8-sig')
sql(migration)
result = sql("SELECT json_build_object('revision',revision,'subject',payload->'lessons'->0->>'subject','rows',(SELECT count(*) FROM public_search_lessons),'group_resources',(SELECT count(*) FROM public_search_resources WHERE kind='groups'),'groups',(SELECT count(*) FROM public_search_groups)) FROM public_snapshot;")
assert json.loads(result) == {'revision': 7, 'subject': 'Предмет', 'rows': 1, 'group_resources': 2, 'groups': 3}, result
print('Миграция заполнила индекс из существующего снимка без изменения его содержимого.', flush=True)
