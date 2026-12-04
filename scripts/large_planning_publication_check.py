"""Сквозная публикация через Planning поверх большого снимка на отдельном CI runner."""
import json
import os
from pathlib import Path
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request

if os.environ.get('GITHUB_ACTIONS') != 'true' or os.environ.get('RUN_PUBLIC_SCALE_TEST') != '1':
    raise SystemExit('Тест изменяет публикации и разрешён только на отдельном runner GitHub Actions.')

BASE = 'http://localhost:8080'
def call(method, path, data=None, token=None, expected=200):
    headers = {'Content-Type': 'application/json'}
    if token:
        headers['Authorization'] = 'Bearer ' + token
    request = urllib.request.Request(BASE + path, data=None if data is None else json.dumps(data).encode(), headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=360) as response:
            status, body = response.status, response.read()
    except urllib.error.HTTPError as error:
        status, body = error.code, error.read()
    assert status == expected, (method, path, status, expected, body[:1500].decode(errors='replace'))
    return json.loads(body) if body else None

def search(group):
    return call('GET', '/api/public/search?' + urllib.parse.urlencode([('kind', 'groups'), ('resource', group)]))

fixture = json.loads(Path('output/scale-test/large-publication-fixture.json').read_text(encoding='utf-8'))
token = call('POST', '/api/auth/login', {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})['token']
assert call('GET', '/api/public/version')['revision'] == 2
before = search('Тест общий поток')
assert before['total'] == 24999, before['total']
assert search('Тест масштаба: группа 00')['total'] == 0
# Большой снимок был подготовлен напрямую в PublishedSchedule в предыдущем тесте.
# Только на одноразовом CI runner синхронизируем последовательность Planning с этой версией.
subprocess.run(['docker', 'compose', '-p', 'studyflow-scale-ci', 'exec', '-T', 'planning-db', 'psql', '-U', 'studyflow', '-d', 'planning', '-v', 'ON_ERROR_STOP=1', '-c', "SELECT setval(pg_get_serial_sequence('publications','revision'), 2, true)"], check=True, capture_output=True)
root = '/api/planning/generated-drafts/' + fixture['draft']
started = time.perf_counter()
plan = call('POST', root + '/publication-preview-selected', {'lessons': [{'workloadId': fixture['workload'], 'number': 1}]}, token)
preview_seconds = round(time.perf_counter() - started, 3)
assert plan['baseRevision'] == 2 and plan['added'] == 1 and plan['updated'] == 0, plan
assert call('GET', '/api/public/version')['revision'] == 2
print(f'Add preview OK: {preview_seconds} s', flush=True)
started = time.perf_counter()
confirmed = call('POST', root + '/publication-plans/' + plan['id'] + '/confirm', token=token)
confirm_seconds = round(time.perf_counter() - started, 3)
assert confirmed['revision'] == 3, confirmed
assert call('GET', '/api/public/version')['revision'] == 3
assert search('Тест общий поток')['total'] == before['total']
assert search('Тест масштаба: группа 00')['total'] == 1
all_rows = call('GET', '/api/public/search?kind=groups')
assert all_rows['total'] == 500000, all_rows['total']
assert any(item['revision'] == 3 and item['delivered'] for item in call('GET', '/api/planning/publications', token=token))
print(f'Add confirm OK: {confirm_seconds} s', flush=True)

# Повторная публикация должна изменить ту же пару, не создать вторую.
prior = search('Тест масштаба: группа 00')['lessons'][0]
source = fixture['lesson']
time_slot = ('10:45', '12:15') if prior['startsAt'] == '09:00' else ('09:00', '10:30')
draft = next(d for d in call('GET', '/api/planning/generated-drafts', token=token) if d['id'] == fixture['draft'])
change = {'version': draft['version'], 'date': source['date'], 'startsAt': time_slot[0], 'endsAt': time_slot[1],
          'teacherId': source['teacherId'], 'roomId': source['roomId']}
updated = call('PUT', f"{root}/lessons/{fixture['workload']}/1", change, token)
assert updated['version'] == draft['version'] + 1
started = time.perf_counter()
edit = call('POST', root + '/publication-preview-selected', {'lessons': [{'workloadId': fixture['workload'], 'number': 1}]}, token)
edit_preview = round(time.perf_counter() - started, 3)
assert edit['baseRevision'] == 3 and edit['added'] == 0 and edit['updated'] == 1, edit
assert search('Тест масштаба: группа 00')['lessons'][0] == prior
print(f'Edit preview OK: {edit_preview} s', flush=True)
started = time.perf_counter()
result = call('POST', root + '/publication-plans/' + edit['id'] + '/confirm', token=token)
edit_confirm = round(time.perf_counter() - started, 3)
assert result['revision'] == 4, result
fixed = search('Тест масштаба: группа 00')
assert fixed['total'] == 1 and fixed['lessons'][0]['startsAt'] == time_slot[0] and fixed['lessons'][0]['id'] == prior['id']
assert search('Тест общий поток')['lessons'] == before['lessons']
assert call('GET', '/api/public/search?kind=groups')['total'] == 500000
assert any(item['revision'] == 4 and item['delivered'] for item in call('GET', '/api/planning/publications', token=token))
report = {'priorSyntheticLessons': 499999, 'finalLessons': 500000, 'addPreviewSeconds': preview_seconds,
          'addConfirmSeconds': confirm_seconds, 'editPreviewSeconds': edit_preview, 'editConfirmSeconds': edit_confirm,
          'revision': 4, 'correctness': 'passed'}
path = Path('output/scale-test/report.json')
overall = json.loads(path.read_text(encoding='utf-8'))
overall['publication_500k'] = report
path.write_text(json.dumps(overall,ensure_ascii=False,indent=2),encoding='utf-8')
print(json.dumps(report,ensure_ascii=False),flush=True)
