"""Жизненный цикл фонового расчёта на отдельном синтетическом стенде, включая kill Planning."""
import argparse
import json
import os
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

def call(method, path, data=None, token=None, expected=200):
    headers = {'Content-Type': 'application/json'}
    if token:
        headers['Authorization'] = 'Bearer ' + token
    request = urllib.request.Request(BASE + path, data=None if data is None else json.dumps(data).encode(), headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            status, body = response.status, response.read()
    except urllib.error.HTTPError as error:
        status, body = error.code, error.read()
    assert status == expected, (path, status, expected, body[:1000])
    return json.loads(body) if body else None

def wait(check, seconds=100):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        value = check()
        if value:
            return value
        time.sleep(.25)
    raise AssertionError('Ожидание условия истекло')

def sql(text):
    return subprocess.check_output(compose + ['exec', '-T', 'planning-db', 'psql', '-U', 'studyflow', '-d', 'planning', '-At', '-c', text], text=True, encoding='utf-8').strip()

token = call('POST', '/api/auth/login', {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})['token']
student = call('POST', '/api/auth/login', {'login': 'student', 'password': os.environ['STUDENT_PASSWORD']})['token']
call('GET', '/api/planning/calculation-jobs', expected=401)
call('POST', '/api/planning/calculation-jobs', {}, student, 403)
tag = 'Фон ' + uuid.uuid4().hex[:8]
def entry(kind, **fields):
    return call('POST', '/api/catalog/' + kind, {'name': tag + kind + uuid.uuid4().hex[:5], **fields}, token, 201)['id']
def planning(kind, value):
    return call('POST', '/api/planning/' + kind, {'version': 0, 'input': value}, token)
def submit(calculation, seconds=5):
    return call('POST', '/api/planning/calculation-jobs', {'calculation': calculation, 'solverSeconds': seconds}, token, 202)['id']
def job(job_id):
    return call('GET', '/api/planning/calculation-jobs/' + job_id, token=token)
def done(job_id):
    row = job(job_id)
    assert row['status'] != 'failed', row
    return row if row['status'] == 'completed' else None

subject = entry('subjects', code=tag)
equipment = entry('equipment')
teachers = [entry('teachers', subjectIds=[subject]) for _ in range(4)]
for _ in range(8):
    entry('rooms', capacity=30, roomType='Лекционная', equipmentIds=[equipment], equipmentKnown=True)
calendar_input = {'name': tag, 'from': '2037-02-02', 'to': '2037-05-24', 'excludedDates': [], 'weeks': [],
                  'slots': [{'weekday': day, 'startsAt': start, 'endsAt': end} for day in range(1, 5) for start, end in [('09:00', '10:30'), ('10:45', '12:15')]]}
calendar = planning('calendars', calendar_input)
workloads = []
for _ in range(16):
    group = entry('groups', studentCount=20)
    workloads.append(planning('workload', {'kind': 'Практика', 'subjectId': subject, 'participants': [{'groupId': group, 'subgroup': 0}],
                     'teacherIds': teachers, 'from': calendar_input['from'], 'to': calendar_input['to'], 'lessonCount': 8,
                     'durationMinutes': 90, 'equipmentIds': [equipment], 'weekLabels': [], 'maxPerWeek': 1})['id'])
request = {'calendarId': calendar['id'], 'workloadIds': workloads, 'spreadAcrossDays': True, 'spreadGroupDays': True, 'minimizeGroupGaps': True, 'preferEarlier': True}
version = call('GET', '/api/public/version')['revision']
draft_count = len(call('GET', '/api/planning/generated-drafts', token=token))
job_id = submit(request, 30)
assert any(x['id'] == job_id for x in call('GET', '/api/planning/calculation-jobs', token=token))
call('POST', f'/api/planning/calculation-jobs/{job_id}/pause', token=student, expected=403)
wait(lambda: (row := job(job_id))['status'] == 'running' and row['placed'] > 0)
saved = call('GET', f'/api/planning/calculation-jobs/{job_id}/checkpoint', token=token)
assert saved['lessons']
# CPU-расчёт больше не удерживает общую транзакционную блокировку Planning.
started = time.monotonic()
planning('calendars', {**calendar_input, 'name': tag + ' параллельная запись'})
assert time.monotonic() - started < 5
assert token not in sql(f"SELECT input::text FROM calculation_jobs WHERE id='{job_id}'")
subprocess.run(compose + ['kill', 'planning'], check=True)
subprocess.run(compose + ['start', 'planning'], check=True)
def recovered():
    try:
        row = job(job_id)
        return row if row['attempts'] >= 2 else None
    except (urllib.error.URLError, AssertionError):
        return None
row = wait(recovered, 60)
assert row['placed'] >= len(saved['lessons']), row
call('POST', f'/api/planning/calculation-jobs/{job_id}/pause', token=token)
wait(lambda: job(job_id)['status'] == 'paused', 15)
paused = call('GET', f'/api/planning/calculation-jobs/{job_id}/checkpoint', token=token)
assert len(paused['lessons']) >= len(saved['lessons'])
call('POST', f'/api/planning/calculation-jobs/{job_id}/resume', token=token)
wait(lambda: done(job_id), 70)
result = call('GET', f'/api/planning/calculation-jobs/{job_id}/result', token=token)
assert len(result['placed']) == 128 and not result['unplaced']
# Независимая проверка конфликтов между найденными парами.
for i, one in enumerate(result['placed']):
    for two in result['placed'][i + 1:]:
        if one['date'] == two['date'] and one['startsAt'] < two['endsAt'] and two['startsAt'] < one['endsAt']:
            assert one['teacherId'] != two['teacherId'] and one['roomId'] != two['roomId']
            assert {p['groupId'] for p in one['participants']}.isdisjoint(p['groupId'] for p in two['participants'])
assert len(call('GET', '/api/planning/generated-drafts', token=token)) == draft_count
assert call('GET', '/api/public/version')['revision'] == version
# Отдельный календарь устаревает, не мешая проверить применение основного результата.
stale_calendar = planning('calendars', {**calendar_input, 'name': tag + ' устаревание'})
stale = submit({**request, 'calendarId': stale_calendar['id'], 'workloadIds': workloads[:1]})
wait(lambda: done(stale))
stale_result = call('GET', f'/api/planning/calculation-jobs/{stale}/result', token=token)
assert len(stale_result['placed']) == 8 and not stale_result['unplaced']
call('PUT', f"/api/planning/calendars/{stale_calendar['id']}", {'version': stale_calendar['version'], 'input': {**calendar_input, 'name': tag + ' изменён'}}, token)
rejected = call('POST', f"/api/planning/workload-calculation/{stale_result['calculationId']}/apply", token=token, expected=409)
assert 'Календарь изменился' in rejected['message'], rejected
call('POST', f"/api/planning/workload-calculation/{result['calculationId']}/apply", token=token)
call('POST', f"/api/planning/workload-calculation/{result['calculationId']}/apply", token=token, expected=409)
assert len(call('GET', '/api/planning/generated-drafts', token=token)) == draft_count + 1
assert call('GET', '/api/public/version')['revision'] == version
print('Фоновые задачи: 128 пар; kill/restart, остановка/продолжение, запись без блокировки, права, конфликты, отдельное применение и защита от повторов проверены.', flush=True)
