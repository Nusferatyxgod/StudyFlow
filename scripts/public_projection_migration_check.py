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

# Новая функция сохраняет неизменённые записи, корректно меняет участников и удаляет устаревшие ресурсы.
incremental = Path('services/PublishedSchedule/Migrations/003_incremental_projection.sql').read_text(encoding='utf-8-sig')
sql(incremental)
modified = {'groups': ['Другая пустая группа'], 'lessons': [
    {'id': 1, 'group': 'Новая группа', 'date': '2027-01-02', 'day': '02.01.2027', 'startsAt': '10:00', 'endsAt': '11:30', 'subject': 'Новый предмет', 'teacher': 'Новый преподаватель', 'room': 'Новая аудитория', 'participants': [{'group': 'Новая группа', 'subgroup': 1}, {'group': 'Новая группа', 'subgroup': 2}]},
    {'id': 2, 'group': 'Вторая группа', 'date': '2027-01-03', 'day': '03.01.2027', 'startsAt': '09:00', 'endsAt': '10:30', 'subject': 'Второй предмет', 'teacher': 'Другой преподаватель', 'room': 'Другая аудитория'}]}
def replace(value):
    sql("SELECT replace_public_search_projection($snapshot$" + json.dumps(value, ensure_ascii=False) + "$snapshot$::jsonb);")
replace(modified)
result = json.loads(sql("SELECT json_build_object('rows',(SELECT count(*) FROM public_search_lessons),'groups',(SELECT array_agg(name ORDER BY name) FROM public_search_groups),'old',(SELECT count(*) FROM public_search_resources WHERE name IN ('Исходная группа','Преподаватель','Аудитория')),'new_group',(SELECT count(*) FROM public_search_resources WHERE kind='groups' AND name='Новая группа'))"))
assert result == {'rows': 2, 'groups': ['Вторая группа', 'Другая пустая группа', 'Новая группа'], 'old': 0, 'new_group': 1}, result
modified['lessons'] = modified['lessons'][1:]
replace(modified)
result = json.loads(sql("SELECT json_build_object('rows',(SELECT count(*) FROM public_search_lessons),'resources',(SELECT count(*) FROM public_search_resources),'old',(SELECT count(*) FROM public_search_resources WHERE name IN ('Новая группа','Новый преподаватель','Новая аудитория')),'groups',(SELECT count(*) FROM public_search_groups))"))
assert result == {'rows': 1, 'resources': 3, 'old': 0, 'groups': 2}, result
print('Инкрементальное обновление проверено для добавления, изменения и удаления занятий.', flush=True)
