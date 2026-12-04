"""Синтетическая нагрузка StudyFlow. Запуск только на отдельном runner GitHub Actions.

Все названия и характеристики вымышлены для теста, не относятся к ДГТУ.
"""
import collections
import datetime as dt
import json
import os
import time
import urllib.error
import urllib.parse
import urllib.request

if os.environ.get('GITHUB_ACTIONS') != 'true' or os.environ.get('RUN_SCALE_TEST') != '1':
    raise SystemExit('Тест создаёт данные и разрешён только на отдельном runner GitHub Actions.')

BASE = 'http://localhost:8080'
report = {'description': 'Синтетические данные, не ДГТУ', 'groups': 32, 'teachers': 24, 'rooms': 12, 'workloads': 48, 'requested_lessons': 192}

def call(method, path, data=None, token=None, expected=200):
    headers = {'Content-Type': 'application/json'}
    if token:
        headers['Authorization'] = 'Bearer ' + token
    request = urllib.request.Request(BASE + path, data=None if data is None else json.dumps(data).encode(), headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=120) as response:
            status, body = response.status, response.read()
    except urllib.error.HTTPError as error:
        status, body = error.code, error.read()
    assert status == expected, (method, path, status, expected, body.decode())
    return json.loads(body) if body else None

session = call('POST', '/api/auth/login', {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})
token = session['token']
def entry(kind, name, **fields):
    return call('POST', '/api/catalog/' + kind, {'name': name, **fields}, token, 201)['id']
def planning(path, value):
    return call('POST', '/api/planning/' + path, {'version': 0, 'input': value}, token)

equipment = [entry('equipment', f'Тест масштаба: оборудование {i}') for i in range(2)]
subjects = [entry('subjects', f'Тест масштаба: дисциплина {i}', code=f'SCALE-{i}') for i in range(4)]
groups = [entry('groups', f'Тест масштаба: группа {i:02}', studentCount=20 + i % 6) for i in range(32)]
teachers = [entry('teachers', f'Тест масштаба: преподаватель {i:02}', subjectIds=[subjects[i % 4]]) for i in range(24)]
rooms = [entry('rooms', f'Тест масштаба: аудитория {i:02}', capacity=40, roomType='Лекционная', equipmentIds=[equipment[i % 2]], equipmentKnown=True) for i in range(12)]
room_equipment = {room: equipment[i % 2] for i, room in enumerate(rooms)}
times = [('09:00', '10:30'), ('10:45', '12:15'), ('13:00', '14:30'), ('14:45', '16:15')]
slots = [{'weekday': day, 'startsAt': start, 'endsAt': end} for day in range(1, 6) for start, end in times]
start, end = '2027-09-06', '2027-10-01'
calendar = planning('calendars', {'name': 'Тест масштаба: четыре недели', 'from': start, 'to': end, 'slots': slots, 'excludedDates': ['2027-09-10'], 'weeks': []})
blocks = []
for kind, ids in [('teachers', teachers[:8]), ('rooms', rooms[:4]), ('groups', groups[:8])]:
    for resource in ids:
        block = {'kind': kind, 'resourceId': resource, 'date': start, 'until': end, 'weekdays': [1], 'excludedDates': [], 'startsAt': '09:00', 'endsAt': '10:30', 'reason': 'Синтетическая недоступность'}
        planning('unavailability', block)
        blocks.append(block)

def workload(group, teacher, subject, equip, count=4, from_date=start, to_date=end):
    return {'kind': 'Практика', 'subjectId': subject, 'participants': [{'groupId': group, 'subgroup': 0}], 'teacherIds': [teacher], 'from': from_date, 'to': to_date, 'lessonCount': count, 'durationMinutes': 90, 'equipmentIds': [equip], 'maxPerWeek': 1, 'weekLabels': []}

# Предварительно сохранённое занятие создаёт внешнюю занятость для основного расчёта.
external_input = workload(groups[0], teachers[0], subjects[0], equipment[0], count=1)
external = planning('workload', external_input)
external_result = call('POST', '/api/planning/workload-calculation/preview', {'calendarId': calendar['id'], 'workloadIds': [external['id']]}, token)
assert len(external_result['placed']) == 1 and not external_result['unplaced'], external_result
call('POST', f"/api/planning/workload-calculation/{external_result['calculationId']}/apply", token=token)
inputs = {}
for i in range(48):
    item = workload(groups[i % 32], teachers[i % 24], subjects[i % 4], equipment[i % 2])
    saved = planning('workload', item)
    inputs[saved['id']] = item

started = time.perf_counter()
result = call('POST', '/api/planning/workload-calculation/preview', {'calendarId': calendar['id'], 'workloadIds': list(inputs)}, token)
report['preview_seconds'] = round(time.perf_counter() - started, 3)
placed = result['placed']
unplaced = sum(row['count'] for row in result['unplaced'])
report.update({'placed': len(placed), 'unplaced': unplaced, 'placement_percent': round(100 * len(placed) / 192, 2), 'unplaced_reasons': result['unplaced'], 'warnings': result['warnings'], 'external_lessons': 1, 'recurring_unavailability': len(blocks), 'calendar_slots_per_week': len(slots)})
assert len(placed) + unplaced == 192, report

# Независимая проверка результата: ресурсы, периоды, недоступность и пересечения.
by_week = collections.Counter()
all_lessons = external_result['placed'] + placed
for lesson in placed:
    source = inputs[lesson['workloadId']]
    assert lesson['teacherId'] in source['teacherIds'] and lesson['subjectId'] == source['subjectId']
    assert lesson['participants'] == source['participants'] and lesson['equipmentIds'] == source['equipmentIds']
    assert room_equipment[lesson['roomId']] in source['equipmentIds']
    day = dt.date.fromisoformat(lesson['date'])
    assert start <= lesson['date'] <= end and lesson['date'] != '2027-09-10' and day.isoweekday() <= 5
    assert any(lesson['startsAt'][:5] == a and lesson['endsAt'][:5] == b for a, b in times)
    by_week[(lesson['workloadId'], day - dt.timedelta(days=day.weekday()))] += 1
    for block in blocks:
        resource = lesson['teacherId'] if block['kind'] == 'teachers' else lesson['roomId'] if block['kind'] == 'rooms' else lesson['participants'][0]['groupId']
        assert not (resource == block['resourceId'] and day.isoweekday() == 1 and lesson['startsAt'][:5] < block['endsAt'] and block['startsAt'] < lesson['endsAt'][:5]), (lesson, block)
assert all(count <= 1 for count in by_week.values()), by_week
for index, one in enumerate(all_lessons):
    for two in all_lessons[index + 1:]:
        if one['date'] != two['date'] or one['startsAt'] >= two['endsAt'] or two['startsAt'] >= one['endsAt']:
            continue
        assert one['teacherId'] != two['teacherId'] and one['roomId'] != two['roomId'] and not ({p['groupId'] for p in one['participants']} & {p['groupId'] for p in two['participants']}), (one, two)
report['independent_conflict_check'] = 'passed'

# Повторяем ту же нагрузку при шести интервалах в неделю: около двух третей
# теоретической вместимости аудиторий, до учёта их оборудования и недоступности.
dense_slots = [slot for slot in slots if slot['weekday'] <= 3 and slot['startsAt'] in ('09:00', '10:45')]
dense_calendar = planning('calendars', {'name': 'Тест масштаба: плотный календарь', 'from': start, 'to': end, 'slots': dense_slots, 'excludedDates': [], 'weeks': []})
started = time.perf_counter()
dense = call('POST', '/api/planning/workload-calculation/preview', {'calendarId': dense_calendar['id'], 'workloadIds': list(inputs)}, token)
dense_seconds = round(time.perf_counter() - started, 3)
dense_unplaced = sum(row['count'] for row in dense['unplaced'])
assert len(dense['placed']) + dense_unplaced == 192, dense
dense_weeks = collections.Counter()
for lesson in dense['placed']:
    source = inputs[lesson['workloadId']]
    day = dt.date.fromisoformat(lesson['date'])
    assert lesson['teacherId'] in source['teacherIds'] and lesson['subjectId'] == source['subjectId']
    assert lesson['participants'] == source['participants'] and lesson['equipmentIds'] == source['equipmentIds']
    assert room_equipment[lesson['roomId']] in source['equipmentIds']
    assert start <= lesson['date'] <= end and day.isoweekday() <= 3 and lesson['startsAt'][:5] in ('09:00', '10:45')
    assert (lesson['startsAt'][:5], lesson['endsAt'][:5]) in times[:2]
    dense_weeks[(lesson['workloadId'], day - dt.timedelta(days=day.weekday()))] += 1
    for block in blocks:
        resource = lesson['teacherId'] if block['kind'] == 'teachers' else lesson['roomId'] if block['kind'] == 'rooms' else lesson['participants'][0]['groupId']
        assert not (resource == block['resourceId'] and day.isoweekday() == 1 and lesson['startsAt'][:5] < block['endsAt'] and block['startsAt'] < lesson['endsAt'][:5]), (lesson, block)
assert all(count <= 1 for count in dense_weeks.values()), dense_weeks
dense_all = external_result['placed'] + dense['placed']
for index, one in enumerate(dense_all):
    for two in dense_all[index + 1:]:
        if one['date'] != two['date'] or one['startsAt'] >= two['endsAt'] or two['startsAt'] >= one['endsAt']:
            continue
        assert one['teacherId'] != two['teacherId'] and one['roomId'] != two['roomId'] and not ({p['groupId'] for p in one['participants']} & {p['groupId'] for p in two['participants']}), (one, two)
if dense_unplaced:
    call('POST', f"/api/planning/workload-calculation/{dense['calculationId']}/apply", token=token, expected=409)
report['dense_scenario'] = {'slots_per_week': len(dense_slots), 'theoretical_room_utilization_percent': round(100 * 192 / (len(dense_slots) * 4 * len(rooms)), 2), 'preview_seconds': dense_seconds, 'placed': len(dense['placed']), 'unplaced': dense_unplaced, 'placement_percent': round(100 * len(dense['placed']) / 192, 2), 'unplaced_reasons': dense['unplaced'], 'warnings': dense['warnings'], 'independent_conflict_check': 'passed', 'partial_apply': 'rejected' if dense_unplaced else 'not_applicable'}

if unplaced:
    call('POST', f"/api/planning/workload-calculation/{result['calculationId']}/apply", token=token, expected=409)
    report['apply'] = 'partial_result_rejected'
else:
    started = time.perf_counter()
    saved = call('POST', f"/api/planning/workload-calculation/{result['calculationId']}/apply", token=token)
    report['apply_seconds'] = round(time.perf_counter() - started, 3)
    assert saved['lessons'] == 192, saved
    report['apply'] = 'full_draft_saved'

# Один слот и два занятия: неполный результат обязан остаться только просмотром.
impossible_calendar = planning('calendars', {'name': 'Тест масштаба: невозможный случай', 'from': '2028-01-03', 'to': '2028-01-03', 'slots': slots[:1], 'excludedDates': [], 'weeks': []})
impossible = planning('workload', workload(groups[0], teachers[0], subjects[0], equipment[0], count=2, from_date='2028-01-03', to_date='2028-01-03'))
result2 = call('POST', '/api/planning/workload-calculation/preview', {'calendarId': impossible_calendar['id'], 'workloadIds': [impossible['id']]}, token)
assert len(result2['placed']) == 1 and sum(row['count'] for row in result2['unplaced']) == 1, result2
call('POST', f"/api/planning/workload-calculation/{result2['calculationId']}/apply", token=token, expected=409)
report['impossible_case'] = 'one_placed_one_unplaced_partial_apply_rejected'
public = call('GET', '/api/public/schedule?group=' + urllib.parse.quote('Тест масштаба: группа 00'))
assert public == [], public
report['automatic_publication'] = 'none_for_test_group'
# Заготовка для последующей проверки публикации поверх большого снимка.
# Дата вне синтетического публичного периода: чужая занятость не маскирует тест доставки.
large_calendar = planning('calendars', {'name': 'Большая публикация: календарь', 'from': '2028-02-07', 'to': '2028-02-07', 'slots': [{'weekday': 1, 'startsAt': '09:00', 'endsAt': '10:30'}, {'weekday': 1, 'startsAt': '10:45', 'endsAt': '12:15'}], 'excludedDates': [], 'weeks': []})
large_work = planning('workload', workload(groups[0], teachers[0], subjects[0], equipment[0], count=1, from_date='2028-02-07', to_date='2028-02-07'))
large_result = call('POST', '/api/planning/workload-calculation/preview', {'calendarId': large_calendar['id'], 'workloadIds': [large_work['id']]}, token)
assert len(large_result['placed']) == 1 and not large_result['unplaced'], large_result
large_draft = call('POST', f"/api/planning/workload-calculation/{large_result['calculationId']}/apply", token=token)
os.makedirs('output/scale-test', exist_ok=True)
with open('output/scale-test/large-publication-fixture.json', 'w', encoding='utf-8') as output:
    json.dump({'draft': large_draft['id'], 'workload': large_work['id'], 'lesson': large_result['placed'][0]}, output)
os.makedirs('output/scale-test', exist_ok=True)
with open('output/scale-test/report.json', 'w', encoding='utf-8') as output:
    json.dump(report, output, ensure_ascii=False, indent=2)
print(json.dumps(report, ensure_ascii=False, indent=2), flush=True)
