"""Изолированная проверка перестановок CP-SAT на 36 синтетических нагрузках."""
import json
import datetime as dt
import subprocess
import uuid
import os
from pathlib import Path
import time
import urllib.error
import urllib.parse
import urllib.request

if os.environ.get('GITHUB_ACTIONS') != 'true' or os.environ.get('RUN_SCALE_TEST') != '1':
    raise SystemExit('Тест создаёт данные и разрешён только на отдельном runner GitHub Actions.')
BASE = 'http://localhost:8080'
def call(method, path, data=None, token=None, expected=200):
    headers = {'Content-Type': 'application/json'}
    if token:
        headers['Authorization'] = 'Bearer ' + token
    req = urllib.request.Request(BASE + path, data=None if data is None else json.dumps(data).encode(), headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=120) as response:
            status, body = response.status, response.read()
    except urllib.error.HTTPError as error:
        status, body = error.code, error.read()
    assert status == expected, (method, path, status, expected, body[:1000].decode(errors='replace'))
    return json.loads(body) if body else None

token = call('POST', '/api/auth/login', {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})['token']
def entry(kind, name, **fields):
    return call('POST', '/api/catalog/' + kind, {'name': name, **fields}, token, 201)['id']
def planning(path, value):
    return call('POST', '/api/planning/' + path, {'version': 0, 'input': value}, token)

subject = entry('subjects', 'Тест перестановок: дисциплина', code='REARRANGE-SCALE')
dates = ['2029-02-05', '2029-02-06', '2029-02-07']
calendar = planning('calendars', {'name': 'Тест перестановок: три дня', 'from': dates[0], 'to': dates[-1], 'slots': [{'weekday': day, 'startsAt': '09:00', 'endsAt': '10:30'} for day in (1, 2, 3)], 'excludedDates': [], 'weeks': []})
workload_ids = []
expected = {}
for team in range(12):
    group = entry('groups', f'Тест перестановок: группа {team:02}', studentCount=20)
    entry('rooms', f'Тест перестановок: аудитория {team:02}', capacity=30, roomType='Лекционная', equipmentIds=[], equipmentKnown=True)
    for role, unavailable, expected_date in [('A', [2], dates[1]), ('B', [1, 2], dates[0]), ('C', [1], dates[2])]:
        teacher = entry('teachers', f'Тест перестановок: преподаватель {team:02}-{role}', subjectIds=[subject])
        for day in unavailable:
            planning('unavailability', {'kind': 'teachers', 'resourceId': teacher, 'date': dates[day], 'startsAt': '09:00', 'endsAt': '10:30', 'reason': 'Синтетическая недоступность'})
        work = planning('workload', {'kind': 'Практика', 'subjectId': subject, 'participants': [{'groupId': group, 'subgroup': 0}], 'teacherIds': [teacher], 'from': dates[0], 'to': dates[-1], 'lessonCount': 1, 'durationMinutes': 90, 'equipmentIds': [], 'weekLabels': []})
        workload_ids.append(work['id'])
        expected[work['id']] = (group, teacher, expected_date)

started = time.perf_counter()
result = call('POST', '/api/planning/workload-calculation/preview', {'calendarId': calendar['id'], 'workloadIds': workload_ids}, token)
seconds = round(time.perf_counter() - started, 3)
assert result['searchMethod'] == 'cp-sat' and len(result['placed']) == len(workload_ids) and not result['unplaced'], result
assert result['searchReport']['initialPlaced'] < len(workload_ids), result['searchReport']
assert result['searchReport']['diagnostics']['outcome'] in ('optimal', 'feasible') and result['searchReport']['diagnostics']['candidatesAccepted'] >= len(workload_ids), result['searchReport']
assert {x['workloadId'] for x in result['placed']} == set(expected)
for lesson in result['placed']:
    group, teacher, expected_date = expected[lesson['workloadId']]
    assert lesson['date'] == expected_date and lesson['teacherId'] == teacher and lesson['participants'] == [{'groupId': group, 'subgroup': 0}], lesson
for index, one in enumerate(result['placed']):
    for two in result['placed'][index + 1:]:
        if one['date'] != two['date']:
            continue
        assert one['teacherId'] != two['teacherId'] and one['roomId'] != two['roomId'] and one['participants'][0]['groupId'] != two['participants'][0]['groupId'], (one, two)
assert call('GET', '/api/public/schedule?' + urllib.parse.urlencode({'group': 'Тест перестановок: группа 00'})) == []
saved = call('POST', f"/api/planning/workload-calculation/{result['calculationId']}/apply", token=token)
assert saved['lessons'] == len(workload_ids), saved
assert call('GET', '/api/public/schedule?' + urllib.parse.urlencode({'group': 'Тест перестановок: группа 00'})) == []
report_path = Path('output/scale-test/report.json')
report = json.loads(report_path.read_text(encoding='utf-8'))
report['cp_sat_rearrangements'] = {'synthetic': True, 'groups': 12, 'workloads': len(workload_ids), 'initialPlaced': result['searchReport']['initialPlaced'], 'placed': len(result['placed']), 'previewSeconds': seconds, 'independentCheck': 'passed', 'automaticPublication': 'none'}
report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps(report['cp_sat_rearrangements'], ensure_ascii=False), flush=True)

# При достижении лимита первый найденный вариант должен остаться в просмотре.
limit_start, limit_end = '2032-01-01', '2032-08-31'
limit_group = entry('groups', 'Тест предела: группа', studentCount=20)
limit_teacher = entry('teachers', 'Тест предела: свободный преподаватель', subjectIds=[subject])
blocked_teacher = entry('teachers', 'Тест предела: занятый преподаватель', subjectIds=[subject])
limit_equipment = entry('equipment', 'Тест предела: уникальное оборудование')
limit_rooms = [entry('rooms', f'Тест предела: аудитория {i:02}', capacity=30, roomType='Лекционная', equipmentIds=[limit_equipment], equipmentKnown=True) for i in range(65)]
limit_slots = [{'weekday': day, 'startsAt': f'{hour:02}:{minute:02}', 'endsAt': f'{(hour * 60 + minute + 30) // 60:02}:{(minute + 30) % 60:02}'}
               for day in range(1, 8) for hour in range(8, 18) for minute in (0, 30)]
limit_calendar = planning('calendars', {'name': 'Тест предела поиска', 'from': limit_start, 'to': limit_end, 'slots': limit_slots, 'excludedDates': [], 'weeks': []})
planning('unavailability', {'kind': 'teachers', 'resourceId': blocked_teacher, 'date': limit_start, 'until': limit_end, 'weekdays': list(range(1, 8)), 'startsAt': '08:00', 'endsAt': '18:00', 'reason': 'Тестовый запрет'})
def limit_workload(teacher, last_date):
    return planning('workload', {'kind': 'Практика', 'subjectId': subject, 'participants': [{'groupId': limit_group, 'subgroup': 0}], 'teacherIds': [teacher], 'from': limit_start, 'to': last_date, 'lessonCount': 1, 'durationMinutes': 30, 'equipmentIds': [limit_equipment], 'weekLabels': []})['id']
first_id = limit_workload(limit_teacher, limit_start)
blocked_id = limit_workload(blocked_teacher, limit_end)
# Недоступный преподаватель проверяется один раз на интервал, а не для каждой аудитории.
early = call('POST', '/api/planning/workload-calculation/preview', {'calendarId': limit_calendar['id'], 'workloadIds': [first_id, blocked_id]}, token)
assert not early['searchReport']['limitReached'] and [x['workloadId'] for x in early['placed']] == [first_id], early
assert len(early['unplaced']) == 1 and early['unplaced'][0]['workloadId'] == blocked_id and 'недоступен' in early['unplaced'][0]['reason'], early
# В другом случае только аудитории недоступны: реальный предел по-прежнему работает.
room_teacher = entry('teachers', 'Тест предела: преподаватель без аудитории', subjectIds=[subject])
planning('unavailability', {'kind': 'teachers', 'resourceId': room_teacher, 'date': limit_start, 'startsAt': '08:00', 'endsAt': '18:00', 'reason': 'Тестовый запрет'})
for room in limit_rooms:
    planning('unavailability', {'kind': 'rooms', 'resourceId': room, 'date': '2032-01-02', 'until': limit_end, 'weekdays': list(range(1, 8)), 'startsAt': '08:00', 'endsAt': '18:00', 'reason': 'Тестовый запрет'})
room_blocked_id = limit_workload(room_teacher, limit_end)
version_before = call('GET', '/api/public/version')['revision']
limited = call('POST', '/api/planning/workload-calculation/preview', {'calendarId': limit_calendar['id'], 'workloadIds': [first_id, room_blocked_id]}, token)
assert limited['searchReport']['limitReached'] and [x['workloadId'] for x in limited['placed']] == [first_id], limited
assert limited['searchReport']['diagnostics']['outcome'] in ('candidate_limit', 'comparison_limit', 'early_limit'), limited['searchReport']
assert len(limited['unplaced']) == 1 and limited['unplaced'][0]['workloadId'] == room_blocked_id and limited['unplaced'][0]['count'] == 1, limited
assert 'не полностью' in limited['unplaced'][0]['reason'], limited
call('POST', f"/api/planning/workload-calculation/{limited['calculationId']}/apply", token=token, expected=409)
assert call('GET', '/api/public/version')['revision'] == version_before
print('Лимит поиска: частичный результат сохранён в просмотре, применение и публикация не выполнены.', flush=True)

# Подтверждённый внешний черновик занимает преподавателя во всех 600 интервалах.
# Прямое создание фикстуры допустимо только на отдельном CI runner (проверка в начале файла).
busy_group = entry('groups', 'Тест внешней занятости: другая группа', studentCount=20)
_ = busy_group
start_date = dt.date(2033, 1, 1)
end_date = start_date + dt.timedelta(days=599)
external_calendar = planning('calendars', {'name': 'Тест внешней занятости', 'from': str(start_date), 'to': str(end_date), 'slots': [{'weekday': day, 'startsAt': '09:00', 'endsAt': '10:30'} for day in range(1, 8)], 'excludedDates': [], 'weeks': []})
external_work = planning('workload', {'kind': 'Практика', 'subjectId': subject, 'participants': [{'groupId': limit_group, 'subgroup': 0}], 'teacherIds': [blocked_teacher], 'from': str(start_date), 'to': str(end_date), 'lessonCount': 1, 'durationMinutes': 90, 'equipmentIds': [limit_equipment], 'weekLabels': []})
external_id = str(uuid.uuid4())
rows = [{'id': i + 1, 'date': str(start_date + dt.timedelta(days=i)), 'startsAt': '09:00', 'endsAt': '10:30', 'subjectLabel': 'Внешняя дисциплина', 'subject': 'Внешняя дисциплина', 'kind': 'Лекция', 'teacher': 'Тест предела: занятый преподаватель', 'room': 'Тест предела: аудитория 00', 'weekTypeId': 0, 'lessonNumber': 1, 'isReplacement': False, 'participants': [{'name': 'Тест внешней занятости: другая группа', 'subgroup': 0}], 'sourceIndices': [], 'sourceRowIds': []} for i in range(600)]
external_document = {'metadata': {}, 'groups': [], 'lessons': rows, 'mappings': [], 'warnings': []}
def db(sql):
    subprocess.run(['docker', 'compose', '-p', 'studyflow-scale-ci', 'exec', '-T', 'planning-db', 'psql', '-U', 'studyflow', '-d', 'planning', '-v', 'ON_ERROR_STOP=1'], input=sql, text=True, check=True, capture_output=True)
db("INSERT INTO imported_drafts(id,archive_sha256,archive,payload,name,state) VALUES ('" + external_id + "','" + external_id + "',decode('00','hex'),$fixture$" + json.dumps(external_document, ensure_ascii=False) + "$fixture$::jsonb,'Внешняя занятость CI','draft');")
try:
    external_result = call('POST', '/api/planning/workload-calculation/preview', {'calendarId': external_calendar['id'], 'workloadIds': [external_work['id']]}, token)
    assert not external_result['placed'] and external_result['unplaced'][0]['count'] == 1, external_result
    diagnostic = external_result['searchReport']['diagnostics']
    assert not external_result['searchReport']['limitReached'] and diagnostic['outcome'] == 'no_candidates' and diagnostic['earlyChecks'] == 600 and diagnostic['candidatesChecked'] == 0, diagnostic
finally:
    db("DELETE FROM imported_drafts WHERE id='" + external_id + "';")
print('Внешняя занятость: 600 интервалов отсечены до перебора 65 аудиторий без достижения лимита.', flush=True)

# Семестр одной группы: 8 нагрузок по 16 пар, 6 допустимых преподавателей,
# 20 подходящих аудиторий, 128 интервалов. Все данные синтетические.
semester_start = dt.date(2034, 9, 4)
semester_end = semester_start + dt.timedelta(weeks=16, days=-1)
semester_group = entry('groups', 'Тест семестра: группа', studentCount=24)
semester_subject = entry('subjects', 'Тест семестра: дисциплина', code='SEMESTER-FACTOR')
semester_equipment = entry('equipment', 'Тест семестра: оборудование')
semester_teachers = [entry('teachers', f'Тест семестра: преподаватель {i}', subjectIds=[semester_subject]) for i in range(6)]
semester_rooms = [entry('rooms', f'Тест семестра: аудитория {i:02}', capacity=30, roomType='Лекционная', equipmentIds=[semester_equipment], equipmentKnown=True) for i in range(20)]
semester_slots = [{'weekday': day, 'startsAt': start, 'endsAt': end}
                  for day in range(1, 5) for start, end in [('09:00', '10:30'), ('10:45', '12:15')]]
semester_calendar = planning('calendars', {'name': 'Синтетический семестр: 16 недель', 'from': str(semester_start), 'to': str(semester_end), 'slots': semester_slots, 'excludedDates': [], 'weeks': []})
semester_ids = []
for i in range(8):
    item = planning('workload', {'kind': f'Практика {i}', 'subjectId': semester_subject, 'participants': [{'groupId': semester_group, 'subgroup': 0}],
                                'teacherIds': semester_teachers, 'from': str(semester_start), 'to': str(semester_end), 'lessonCount': 16,
                                'durationMinutes': 90, 'equipmentIds': [semester_equipment], 'maxPerWeek': 1, 'weekLabels': []})
    semester_ids.append(item['id'])
public_before = call('GET', '/api/public/version')['revision']
started = time.perf_counter()
semester = call('POST', '/api/planning/workload-calculation/preview',
                {'calendarId': semester_calendar['id'], 'workloadIds': semester_ids, 'spreadAcrossDays': True, 'preferEarlier': True}, token)
semester_seconds = round(time.perf_counter() - started, 3)
assert len(semester['placed']) == 128 and not semester['unplaced'], semester
diagnostic = semester['searchReport']['diagnostics']
assert diagnostic['outcome'] in ('optimal', 'feasible'), diagnostic
assert diagnostic['earlyChecks'] == 8 * 128 * 6 and diagnostic['candidatesChecked'] == 8 * 128 * 20, diagnostic
counts, weekly, used_slots = {}, {}, set()
for lesson in semester['placed']:
    wid = lesson['workloadId']
    date = dt.date.fromisoformat(lesson['date'])
    assert wid in semester_ids and lesson['subjectId'] == semester_subject
    assert lesson['participants'] == [{'groupId': semester_group, 'subgroup': 0}]
    assert lesson['teacherId'] in semester_teachers and lesson['roomId'] in semester_rooms and not lesson['capacityUnchecked']
    assert lesson['equipmentIds'] == [semester_equipment]
    assert semester_start <= date <= semester_end and 1 <= date.isoweekday() <= 4
    assert (lesson['startsAt'][:5], lesson['endsAt'][:5]) in [('09:00', '10:30'), ('10:45', '12:15')]
    key = (date, lesson['startsAt'])
    assert key not in used_slots, lesson
    used_slots.add(key)
    counts[wid] = counts.get(wid, 0) + 1
    week = (wid, date - dt.timedelta(days=date.weekday()))
    weekly[week] = weekly.get(week, 0) + 1
assert set(counts) == set(semester_ids) and all(count == 16 for count in counts.values()), counts
assert len(weekly) == 128 and all(count == 1 for count in weekly.values()), weekly
semester_draft = call('POST', f"/api/planning/workload-calculation/{semester['calculationId']}/apply", token=token)
assert semester_draft['lessons'] == 128, semester_draft
call('POST', f"/api/planning/workload-calculation/{semester['calculationId']}/apply", token=token, expected=409)
saved_drafts = call('GET', '/api/planning/generated-drafts', token=token)
assert sum(draft['id'] == semester_draft['id'] for draft in saved_drafts) == 1, saved_drafts
remainder = call('POST', '/api/planning/workload-calculation/preview',
                 {'calendarId': semester_calendar['id'], 'workloadIds': semester_ids}, token)
assert not remainder['placed'] and not remainder['unplaced'], remainder
assert call('GET', '/api/public/version')['revision'] == public_before
report = json.loads(report_path.read_text(encoding='utf-8'))
report['semester_factorization'] = {
    'synthetic': True, 'weeks': 16, 'workloads': 8, 'placed': 128,
    'cartesianCombinationsBefore': 8 * 128 * 6 * 20,
    'teacherChecks': diagnostic['earlyChecks'], 'roomChecks': diagnostic['candidatesChecked'],
    'solverOutcome': diagnostic['outcome'], 'previewSeconds': semester_seconds,
    'independentCheck': 'passed', 'savedDraft': True, 'idempotentApply': True,
    'recalculationRemaining': 0, 'automaticPublication': 'none'
}
report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps(report['semester_factorization'], ensure_ascii=False), flush=True)
