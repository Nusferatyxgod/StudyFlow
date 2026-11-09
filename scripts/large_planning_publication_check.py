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
assert before['total'] == 16999, before['total']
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
started = time.perf_counter()
confirmed = call('POST', root + '/publication-plans/' + plan['id'] + '/confirm', token=token)
confirm_seconds = round(time.perf_counter() - started, 3)
assert confirmed['revision'] == 3, confirmed
assert call('GET', '/api/public/version')['revision'] == 3
assert search('Тест общий поток')['total'] == before['total']
assert search('Тест масштаба: группа 00')['total'] == 1
all_rows = call('GET', '/api/public/search?kind=groups')
assert all_rows['total'] == 340000, all_rows['total']
assert any(item['revision'] == 3 and item['delivered'] for item in call('GET', '/api/planning/publications', token=token))
print(json.dumps({'priorSyntheticLessons': 339999, 'finalLessons': all_rows['total'], 'previewSeconds': preview_seconds, 'confirmSeconds': confirm_seconds, 'revision': 3, 'correctness': 'passed'}, ensure_ascii=False), flush=True)
