"""Заполнение через API; предположения отделены от исходных данных. Не публикует расписание."""
import argparse
from collections import Counter, defaultdict
import json
import os
from pathlib import Path
import re
import urllib.request
import urllib.error

parser = argparse.ArgumentParser()
parser.add_argument('folder', type=Path)
parser.add_argument('--url', default='http://localhost:8080')
parser.add_argument('--output', type=Path, required=True)
args = parser.parse_args()
args.output.mkdir(parents=True, exist_ok=True)

def call(method, path, body=None, content_type='application/json'):
    headers = {'Content-Type': content_type}
    if token: headers['Authorization'] = 'Bearer ' + token
    if body is not None and not isinstance(body, bytes): body = json.dumps(body).encode()
    try:
        with urllib.request.urlopen(urllib.request.Request(args.url + path, body, headers, method=method), timeout=180) as response:
            data = response.read()
    except urllib.error.HTTPError as error:
        raise RuntimeError(f'{method} {path}: {error.code}: {error.read()[:500]!r}') from None
    return json.loads(data) if data else None

token = None
token = call('POST', '/api/auth/login', {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})['token']
before = call('GET', '/api/catalog/snapshot')
public = call('GET', '/api/public/version')
manual = call('GET', '/api/planning/lessons')
# До первого изменения сохраняем рабочие значения. Не перезаписываем предыдущий запуск.
backup = args.output / 'before.json'
if backup.exists(): raise RuntimeError('Выберите новую папку отчёта: резервная копия уже существует.')
backup.write_text(json.dumps(before, ensure_ascii=False, indent=2), encoding='utf-8')
source = {kind: json.loads((args.folder / (kind + '.json')).read_bytes())['items'] for kind in ['groups', 'subjects', 'teachers', 'rooms', 'lessons']}
raw_subjects = (args.folder / 'subjects.json').read_bytes()

def preview(choices):
    boundary = 'StudyFlowTestCatalog2026'
    body = bytearray()
    for key, value in [('namespace', 'dgtu'), ('choices', json.dumps(choices))]:
        body.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n'.encode())
    body.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="subjects.json"\r\n\r\n'.encode())
    body.extend(raw_subjects); body.extend(f'\r\n--{boundary}--\r\n'.encode())
    return call('POST', '/api/catalog/imports/preview', bytes(body), 'multipart/form-data; boundary=' + boundary)

# В первом проходе создаём однозначные строки. Дубликаты привязываем явно во втором.
snapshot = before
choices = {'subjects:' + row['id']: next(e['id'] for e in snapshot['subjects'] if e['name'] == row['name'].strip()) for row in source['subjects'] if any(e['name'] == row['name'].strip() for e in snapshot['subjects'])}
plan = preview(choices)
for row in plan['rows']:
    if row['action'] == 'conflict': choices[row['key']] = 0
plan = preview(choices)
assert plan['conflicts'] == 0
call('POST', '/api/catalog/imports/' + plan['id'] + '/confirm')
snapshot = call('GET', '/api/catalog/snapshot')
# Создаём одну запись для каждого ещё отсутствующего точного названия.
for row in source['subjects']:
    name = row['name'].strip()
    if not any(e['name'] == name for e in snapshot['subjects']):
        snapshot['subjects'].append(call('POST', '/api/catalog/subjects', {'name': name}))
choices = {'subjects:' + row['id']: next(e['id'] for e in snapshot['subjects'] if e['name'] == row['name'].strip()) for row in source['subjects']}
plan = preview(choices)
assert plan['conflicts'] == 0, [(r['externalId'], r['message']) for r in plan['rows'] if r['action'] == 'conflict']
call('POST', '/api/catalog/imports/' + plan['id'] + '/confirm')
snapshot = call('GET', '/api/catalog/snapshot')

def index(kind):
    wanted = {row['id'] for row in source[kind]}
    result = {}
    for entry in snapshot[kind]:
        for sid in set(entry['sourceIds']) & wanted:
            if sid in result and result[sid]['id'] != entry['id']:
                raise RuntimeError(f'Неоднозначная привязка {kind}: {sid}')
            result[sid] = entry
    if set(result) != wanted: raise RuntimeError(f'Сначала импортируйте все {kind} через Catalog.')
    return result

subjects, teachers, rooms, groups = (index(k) for k in ['subjects', 'teachers', 'rooms', 'groups'])
assert all(row['id'] in subjects for row in source['subjects']), 'Не все исходные дисциплины связаны'
profiles = {
    'computer': ('Компьютерная', 30, ['Компьютеры', 'Проектор'], 30, 'Компьютерная'),
    'chemical': ('Лаборатория', 24, ['Химическое лабораторное оборудование'], 0, 'Химическая'),
    'engineering': ('Лаборатория', 24, ['Инженерные лабораторные стенды'], 0, 'Инженерная'),
    'physics': ('Лаборатория', 24, ['Физическое лабораторное оборудование'], 0, 'Физическая'),
    'sport': (None, 30, ['Спортивный инвентарь'], 0, 'Спортивная'),
    'lecture': ('Лекционная', 90, ['Проектор'], 0, 'Лекционная'),
    'ordinary': ('Лекционная', 30, [], 0, 'Общая учебная'),
}

def subject_profile(name):
    name = name.casefold()
    if re.search(r'программ|информатик|баз[ыа] данных|алгоритм|компьютер|вычислит|цифров|сетев|веб|информационн.*(систем|технолог|безопас)', name): return 'computer'
    if 'хим' in name: return 'chemical'
    if re.search(r'электротех|электрон|робот|схемотех|мехатрон|технология.*обработ|металловед', name): return 'engineering'
    if 'физик' in name and 'физическ' not in name: return 'physics'
    if re.search(r'физическ.*культур|спорт', name): return 'sport'
    return 'ordinary'

equipment = {e['name']: e['id'] for e in snapshot['equipment']}
for name in sorted({n for p in profiles.values() for n in p[2]}):
    if name not in equipment: equipment[name] = call('POST', '/api/catalog/equipment', {'name': name})['id']

def annotate(kind, entry, status, fields, reason, **extra):
    value = dict(status=status, fields=fields, reason=reason, computerCount=None, profile=None, requirements=None, evidence=None)
    value.update(extra)
    if value['requirements'] is not None:
        value['requirements'] = [dict(software=None, **r) for r in value['requirements']]
    if entry.get('characteristics') != value:
        call('PUT', f'/api/catalog/{kind}/{entry["id"]}/characteristics', value)
    entry['characteristics'] = value

changes = Counter()
for e in {e['id']:e for e in groups.values()}.values():
    if e['studentCount'] is None:
        annotate('groups', e, 'test', ['studentCount'], 'Тестовое предположение: 30 студентов. Численность не предоставлена источником ДГТУ.')
        call('PUT', '/api/catalog/groups/' + str(e['id']), {'name': e['name'], 'studentCount': 30})
        changes['groupsFilled'] += 1

for e in {e['id']:e for e in subjects.values()}.values():
    if (e.get('characteristics') or {}).get('status') == 'confirmed' or (e.get('characteristics') or {}).get('evidence'): continue
    profile = subject_profile(e['name'])
    practice = profiles[profile][2]
    if profile == 'computer': practice = ['Компьютеры']
    if profile in ['physics', 'chemical', 'engineering']: practice = []
    requirements = [dict(kind='lecture', equipment=['Проектор']), dict(kind='practice', equipment=practice), dict(kind='laboratory', equipment=profiles[profile][2] if profile != 'computer' else ['Компьютеры'])]
    annotate('subjects', e, 'test', ['requirements'], 'Редактируемые тестовые требования по названию дисциплины. Не нормативы ДГТУ; конкретное ПО ещё требует уточнения.', profile=profiles[profile][4], requirements=requirements)

teacher_subjects = defaultdict(set)
room_votes = defaultdict(Counter)
for lesson in source['lessons']:
    subject = subjects.get(lesson['subjectId'])
    if subject is None: continue
    for tid in lesson.get('teacherIds') or []:
        if tid in teachers: teacher_subjects[teachers[tid]['id']].add(subject['id'])
    room = rooms.get(lesson['roomId'])
    if room:
        profile = subject_profile(subject['name'])
        kind = (lesson.get('lessonType') or {}).get('code')
        if kind == 'lecture': profile = 'lecture'
        elif kind not in ['practice', 'laboratory']: profile = 'ordinary'
        elif kind != 'laboratory' and profile in ['chemical', 'physics', 'engineering']: profile = 'ordinary'
        room_votes[room['id']][profile] += 1

for e in {e['id']:e for e in teachers.values()}.values():
    observed = teacher_subjects[e['id']]
    ids = sorted(set(e['subjectIds']) | observed)
    if ids != e['subjectIds']:
        annotate('teachers', e, 'observed', ['subjectIds'], 'Связи дополнены по занятиям снимка ДГТУ 2026–2027. Прежние связи сохранены. Это наблюдаемые дисциплины, не полный перечень квалификаций.')
        call('PUT', '/api/catalog/teachers/' + str(e['id']), {'name': e['name'], 'subjectIds': ids})
        changes['teachersLinked'] += 1
    changes['observedTeacherSubjectLinks'] += len(observed)

review = []
for e in {e['id']:e for e in rooms.values()}.values():
    if (e.get('characteristics') or {}).get('evidence'): continue
    votes = room_votes[e['id']]
    profile = votes.most_common(1)[0][0] if votes else 'ordinary'
    if re.search(r'манеж|спортзал|стадион', e['name'], re.I): profile = 'sport'
    if re.search(r'компьютер', e['name'], re.I): profile = 'computer'
    if len([p for p in votes if p not in ['ordinary', 'lecture']]) > 1:
        review.append({'room': e['name'], 'votes': dict(votes), 'selected': profile})
    room_type, capacity, names, pcs, label = profiles[profile]
    fields = []
    body = {k:e[k] for k in ['name', 'capacity', 'roomType', 'equipmentIds', 'equipmentKnown']}
    if e['capacity'] is None: body['capacity'] = capacity; fields.append('capacity')
    if e['roomType'] is None and room_type is not None: body['roomType'] = room_type; fields.append('roomType')
    if not e['equipmentKnown']:
        body['equipmentIds'] = sorted(set(e['equipmentIds']) | {equipment[n] for n in names})
        body['equipmentKnown'] = True; fields.extend(['equipmentIds', 'equipmentKnown'])
    if fields:
        annotate('rooms', e, 'test', fields + ['profile', 'computerCount'], f'Тестовый профиль по преобладающим занятиям: {label}. Вместимость из фиксированного профиля, не из назначенных групп. Оснащение не подтверждено ДГТУ. Частоты: {dict(votes)}.', profile=label, computerCount=pcs)
        call('PUT', '/api/catalog/rooms/' + str(e['id']), body)
        changes['roomsFilled'] += 1
        changes['profile:' + profile] += 1

after = call('GET', '/api/catalog/snapshot')
assert public == call('GET', '/api/public/version'), 'Изменилась публикация'
assert manual == call('GET', '/api/planning/lessons'), 'Изменился ручной черновик'
assert all(any(row['id'] in e['sourceIds'] for e in after['subjects']) for row in source['subjects'])
for tid, ids in teacher_subjects.items(): assert ids <= set(next(e for e in after['teachers'] if e['id'] == tid)['subjectIds'])
report = dict(changes=changes, sourceSubjects=len(source['subjects']), linkedSubjects=len({e['id'] for e in subjects.values()}), mixedRooms=review, publication=public)
(args.output / 'after.json').write_text(json.dumps(after, ensure_ascii=False, indent=2), encoding='utf-8')
(args.output / 'report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps(report | {'mixedRooms':len(review)}, ensure_ascii=False))
