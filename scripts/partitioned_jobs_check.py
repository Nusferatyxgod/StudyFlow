"""Изолированная проверка расчёта 240 пар частями с общими ресурсами и единым применением."""
import argparse
from collections import Counter
import datetime as dt
import json
import os
from pathlib import Path
import subprocess
import time
import urllib.error
import urllib.request
import uuid

parser = argparse.ArgumentParser()
parser.add_argument('--project', required=True, choices=['studyflow-jobs-ci'])
args = parser.parse_args()
BASE = os.environ.get('STUDYFLOW_URL', 'http://localhost:8080')
compose = ['docker', 'compose', '-p', args.project, '--env-file', '.env.example']
running = subprocess.check_output(compose + ['ps', '--status', 'running', '--services'], text=True, encoding='utf-8').splitlines()
assert 'planning' in running, 'Нужен отдельный работающий стенд studyflow-jobs-ci.'


def call(method, path, data=None, token=None, expected=200):
    headers = {'Content-Type': 'application/json'}
    if token:
        headers['Authorization'] = 'Bearer ' + token
    request = urllib.request.Request(BASE + path, data=None if data is None else json.dumps(data).encode(), headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=90) as response:
            status, body = response.status, response.read()
    except urllib.error.HTTPError as error:
        status, body = error.code, error.read()
    assert status == expected, (path, status, expected, body[:1000])
    return json.loads(body) if body else None


def wait(check, seconds=100):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        result = check()
        if result:
            return result
        time.sleep(.25)
    raise AssertionError('Фоновая задача не завершилась в отведённое время.')


token = call('POST', '/api/auth/login', {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})['token']
tag = 'Части ' + uuid.uuid4().hex[:8]


def entry(kind, **fields):
    return call('POST', '/api/catalog/' + kind, {'name': tag + kind + uuid.uuid4().hex[:5], **fields}, token, 201)['id']


def planning(kind, value):
    return call('POST', '/api/planning/' + kind, {'version': 0, 'input': value}, token)


def submit(calculation):
    return call('POST', '/api/planning/calculation-jobs', {'calculation': calculation, 'solverSeconds': 60}, token, 202)['id']


def done(job_id):
    row = call('GET', f'/api/planning/calculation-jobs/{job_id}', token=token)
    assert row['status'] != 'failed', row
    return row if row['status'] == 'completed' else None


subject = entry('subjects', code=tag)
equipment = entry('equipment')
teachers = [entry('teachers', subjectIds=[subject]) for _ in range(4)]
rooms = [entry('rooms', capacity=30, roomType='Лекционная', equipmentIds=[equipment], equipmentKnown=True) for _ in range(8)]
first_day = dt.date(2039, 2, 1)
first_day += dt.timedelta(days=(-first_day.weekday()) % 7)
last_day = first_day + dt.timedelta(days=41)
times = [('09:00', '10:30'), ('10:45', '12:15'), ('13:00', '14:30')]
calendar_input = {'name': tag, 'from': first_day.isoformat(), 'to': last_day.isoformat(), 'excludedDates': [], 'weeks': [],
                  'slots': [{'weekday': day, 'startsAt': start, 'endsAt': end} for day in range(1, 6) for start, end in times]}
calendar = planning('calendars', calendar_input)
workloads = []
expected = {}
for index in range(60):
    group = entry('groups', studentCount=20)
    allowed_teachers = [teachers[index % 4]] if index % 5 == 0 else [teachers[index % 4], teachers[(index + 1) % 4]]
    workload_input = {'kind': 'Практика', 'subjectId': subject, 'participants': [{'groupId': group, 'subgroup': 0}],
                      'teacherIds': allowed_teachers, 'from': first_day.isoformat(), 'to': last_day.isoformat(),
                      'lessonCount': 4, 'durationMinutes': 90, 'equipmentIds': [equipment], 'weekLabels': [], 'maxPerWeek': 1}
    workload = planning('workload', workload_input)
    workloads.append(workload['id'])
    expected[workload['id']] = workload_input
request = {'calendarId': calendar['id'], 'workloadIds': workloads}

# Границы запроса проверяются отдельно от успеха большого фонового расчёта.
limited = call('POST', '/api/planning/workload-calculation/preview', request, token, 400)
assert '50' in limited['message'], limited
too_many = call('POST', '/api/planning/calculation-jobs',
                {'calculation': {**request, 'workloadIds': list(range(1, 1002))}, 'solverSeconds': 60}, token, 400)
assert '1000' in too_many['message'], too_many
# Для проверки 10 000 пар достаточно 11 записей по 1000; 1001 запись создавать не нужно.
oversized = []
for _ in range(11):
    value = {**expected[workloads[0]], 'lessonCount': 1000, 'maxPerWeek': None}
    oversized.append(planning('workload', value)['id'])
too_large = call('POST', '/api/planning/calculation-jobs',
                 {'calculation': {**request, 'workloadIds': oversized}, 'solverSeconds': 60}, token, 400)
assert '10000' in too_large['message'], too_large
interactive_large = call('POST', '/api/planning/workload-calculation/preview', {**request, 'workloadIds': oversized[:1]}, token, 400)
assert '200' in interactive_large['message'], interactive_large

published_before = call('GET', '/api/public/version')['revision']
draft_count = len(call('GET', '/api/planning/generated-drafts', token=token))
started = time.monotonic()
job_id = submit(request)
status = wait(lambda: done(job_id))
elapsed = round(time.monotonic() - started, 3)
result = call('GET', f'/api/planning/calculation-jobs/{job_id}/result', token=token)
assert result['searchMethod'] == 'partitioned', result['searchMethod']
assert len(result['placed']) == 240 and not result['unplaced'], (len(result['placed']), result['unplaced'])
assert result['partitionReport']['parts'] >= 3, result['partitionReport']
assert result['partitionReport']['budgetExhausted'] is False, result['partitionReport']
assert status['placed'] == status['total'] == 240, status
checkpoint = call('GET', f'/api/planning/calculation-jobs/{job_id}/checkpoint', token=token)
assert checkpoint['lessons'] == result['placed'], 'Контрольная точка отличается от общего итога.'

# Независимые проверки не используют диагностический итог самого решателя.
counts = Counter(lesson['workloadId'] for lesson in result['placed'])
assert counts == Counter({workload: 4 for workload in workloads}), counts
weeks = Counter()
for workload in workloads:
    assert sorted(lesson['number'] for lesson in result['placed'] if lesson['workloadId'] == workload) == [1, 2, 3, 4]
for lesson in result['placed']:
    source = expected[lesson['workloadId']]
    day = dt.date.fromisoformat(lesson['date'])
    weeks[lesson['workloadId'], day - dt.timedelta(days=day.weekday())] += 1
    assert first_day <= day <= last_day and day.weekday() < 5
    assert (lesson['startsAt'][:5], lesson['endsAt'][:5]) in times
    assert lesson['subjectId'] == subject and lesson['kind'] == 'Практика'
    assert lesson['participants'] == source['participants']
    assert lesson['teacherId'] in source['teacherIds'] and lesson['roomId'] in rooms
    assert lesson['equipmentIds'] == [equipment] and not lesson['capacityUnchecked']
assert max(weeks.values()) == 1, weeks
for index, one in enumerate(result['placed']):
    for two in result['placed'][index + 1:]:
        if one['date'] == two['date'] and one['startsAt'] < two['endsAt'] and two['startsAt'] < one['endsAt']:
            assert one['teacherId'] != two['teacherId'] and one['roomId'] != two['roomId'], (one, two)
            assert {p['groupId'] for p in one['participants']}.isdisjoint(p['groupId'] for p in two['participants']), (one, two)
assert len(call('GET', '/api/planning/generated-drafts', token=token)) == draft_count
assert call('GET', '/api/public/version')['revision'] == published_before

# Вторая задача фиксирует тот же остаток до применения первой.
stale_job = submit(request)
wait(lambda: done(stale_job))
stale = call('GET', f'/api/planning/calculation-jobs/{stale_job}/result', token=token)
assert len(stale['placed']) == 240 and not stale['unplaced']

# Новое ручное занятие после расчёта должно блокировать применение целиком.
lesson = result['placed'][0]
manual = call('POST', '/api/planning/lessons', {
    'groupId': lesson['participants'][0]['groupId'], 'teacherId': lesson['teacherId'], 'subjectId': subject,
    'roomId': lesson['roomId'], 'date': lesson['date'], 'startsAt': lesson['startsAt'], 'endsAt': lesson['endsAt'], 'equipmentIds': [equipment],
}, token)
try:
    conflict = call('POST', f"/api/planning/workload-calculation/{result['calculationId']}/apply", token=token, expected=409)
    assert 'Пересечение' in conflict['message'], conflict
    assert len(call('GET', '/api/planning/generated-drafts', token=token)) == draft_count
finally:
    call('DELETE', f"/api/planning/lessons/{manual['id']}", token=token, expected=204)

applied = call('POST', f"/api/planning/workload-calculation/{result['calculationId']}/apply", token=token)
assert applied['lessons'] == 240, applied
drafts = call('GET', '/api/planning/generated-drafts', token=token)
assert len(drafts) == draft_count + 1
assert len(next(draft for draft in drafts if draft['id'] == applied['id'])['lessons']) == 240
call('POST', f"/api/planning/workload-calculation/{result['calculationId']}/apply", token=token, expected=409)
stale_rejection = call('POST', f"/api/planning/workload-calculation/{stale['calculationId']}/apply", token=token, expected=409)
assert 'За это время часть нагрузки' in stale_rejection['message'], stale_rejection
assert len(call('GET', '/api/planning/generated-drafts', token=token)) == draft_count + 1
assert call('GET', '/api/public/version')['revision'] == published_before

report = {'synthetic': True, 'workloads': 60, 'lessons': 240, 'teachers': 4, 'rooms': 8,
          'elapsedSeconds': elapsed, 'partitionReport': result['partitionReport'], 'independentValidation': 'passed',
          'singleDraft': True, 'staleAssignedRejected': True, 'newGlobalConflictRejected': True, 'automaticPublication': 'none'}
report_path = Path('output/test-data/partitioned-jobs-report.json')
report_path.parent.mkdir(parents=True, exist_ok=True)
report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps(report, ensure_ascii=False), flush=True)
