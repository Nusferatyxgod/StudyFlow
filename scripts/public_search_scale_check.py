"""Проверка публичного поиска на синтетическом снимке в изолированном CI."""
from concurrent.futures import ThreadPoolExecutor
from datetime import date, timedelta
import json
import os
import threading
import time
import urllib.error
import urllib.parse
import urllib.request

if os.environ.get('GITHUB_ACTIONS') != 'true' or os.environ.get('RUN_PUBLIC_SCALE_TEST') != '1':
    raise SystemExit('Тест публикует данные и разрешён только на отдельном runner GitHub Actions.')
BASE = 'http://localhost:5103'
KEY = os.environ['PUBLICATION_KEY']
SNAPSHOT_ROWS = 500_000
PAGE_SIZE = 50
ROWS_PER_DATE = SNAPSHOT_ROWS // 20

def request(method, path, payload=None, expected=200, internal=False):
    headers = {'Content-Type': 'application/json'}
    if internal:
        headers['X-Publish-Key'] = KEY
    encoded = json.dumps(payload, ensure_ascii=False, separators=(',', ':')).encode('utf-8') if payload is not None else None
    req = urllib.request.Request(BASE + path, data=encoded, method=method, headers=headers)
    try:
        with urllib.request.urlopen(req, timeout=360) as response:
            status, body = response.status, response.read()
    except urllib.error.HTTPError as error:
        status, body = error.code, error.read()
    assert status == expected, (method, path, status, expected, body[:1000])
    return json.loads(body) if body else None

def search(kind='groups', query='', resources=(), page=1):
    params = [('kind', kind), ('q', query), ('page', str(page))] + [('resource', x) for x in resources]
    return request('GET', '/api/public/search?' + urllib.parse.urlencode(params))

assert request('GET', '/api/public/version')['revision'] == 0
assert 'демонстрационное расписание' in request('GET', '/api/public/notice')['notice']
rows = []
start = date(2027, 9, 6)
for number in range(1, SNAPSHOT_ROWS + 1):
    group = f'Тест группа {number % 300:03}'
    day = (start + timedelta(days=number % 20)).isoformat()
    subject = 'Тест 100% литерал' if number == 1 else 'Тест _ литерал' if number == 2 else 'Тест дисциплина'
    if number == SNAPSHOT_ROWS:
        group, subject = 'Тест атомарности', 'Тест атомарности'
    row = {'id': number, 'group': group, 'day': day, 'startsAt': '09:00', 'endsAt': '10:30', 'subject': subject, 'teacher': f'Тест преподаватель {number % 40:02}', 'room': f'Тест аудитория {number % 20:02}', 'date': day}
    if number % 20 == 0:
        row['participants'] = [{'group': group, 'subgroup': 1}, {'group': group, 'subgroup': 2}, {'group': 'Тест общий поток', 'subgroup': 0}]
    rows.append(row)
snapshot = {'revision': 1, 'timeZone': 'Europe/Moscow', 'lessons': rows, 'groups': ['Тест группа без занятий']}
started = time.perf_counter()
request('PUT', '/api/internal/snapshot', snapshot, internal=True)
write_seconds = round(time.perf_counter() - started, 3)
# Лимит включительно: 500 000 приняты, 500 001 отклонена без смены версии.
extra = {**rows[0], 'id': SNAPSHOT_ROWS + 1}
request('PUT', '/api/internal/snapshot', {**snapshot, 'revision': 2, 'baseRevision': 1, 'lessons': [*rows, extra]}, expected=400, internal=True)
assert request('GET', '/api/public/version')['revision'] == 1
# Выборка занятости возвращает только запрошенные даты и согласованную версию.
request('POST', '/api/internal/occupancy', [start.isoformat()], expected=401)
request('POST', '/api/internal/occupancy', ['ошибка'], expected=400, internal=True)
occupied = request('POST', '/api/internal/occupancy', [start.isoformat()], internal=True)
assert occupied['revision'] == 1 and len(occupied['lessons']) == ROWS_PER_DATE
assert all(lesson['date'] == start.isoformat() for lesson in occupied['lessons'])
assert request('POST', '/api/internal/occupancy', [], internal=True)['lessons'] == []
assert request('GET', '/api/public/notice')['notice'] is None
assert 'Тест группа без занятий' in request('GET', '/api/public/groups')
resources = request('GET', '/api/public/resources?kind=groups')
assert 'Тест группа без занятий' in resources and 'Тест общий поток' in resources
assert search(query='%')['total'] == 1
assert search(query='_')['total'] == 1
assert search(query='тест дисциплина')['total'] == SNAPSHOT_ROWS - 3
assert search(query='ТЕСТ ДИСЦИПЛИНА')['total'] == SNAPSHOT_ROWS - 3
assert search(resources=['Тест общий поток'])['total'] == ROWS_PER_DATE
assert len(request('GET', '/api/public/schedule?' + urllib.parse.urlencode({'group': 'Тест общий поток'}))) == ROWS_PER_DATE
assert search(resources=['Тест группа без занятий'])['total'] == 0
assert search(resources=['Тест общий поток', 'Тест группа 000'])['total'] == ROWS_PER_DATE
first = search(page=1)
last = search(page=SNAPSHOT_ROWS // PAGE_SIZE)
assert first['total'] == SNAPSHOT_ROWS and len(first['lessons']) == 50
assert last['total'] == SNAPSHOT_ROWS and len(last['lessons']) == 50
assert request('GET', f'/api/public/search?kind=groups&page={SNAPSHOT_ROWS // PAGE_SIZE + 1}', expected=400) is None
started = time.perf_counter()
for _ in range(5):
    result = search(kind='teachers', resources=['Тест преподаватель 01'])
    assert result['total'] > 0 and len(result['lessons']) == 50
read_seconds = round((time.perf_counter() - started) / 5, 3)
# Идемпотентный повтор и устаревшая базовая версия не меняют опубликованное состояние.
request('PUT', '/api/internal/snapshot', snapshot, internal=True)
request('PUT', '/api/internal/snapshot', {'revision': 2, 'baseRevision': 0, 'timeZone': 'Europe/Moscow', 'lessons': []}, expected=409, internal=True)
assert search()['total'] == SNAPSHOT_ROWS

stop = threading.Event()
observations = []
def reader():
    while not stop.is_set():
        response = search(query='Тест атомарности')
        observations.append((response['total'], len(response['lessons'])))
        assert (response['total'], len(response['lessons'])) in ((1, 1), (0, 0)), response
with ThreadPoolExecutor(max_workers=2) as pool:
    readers = [pool.submit(reader) for _ in range(2)]
    try:
        time.sleep(.5)
        request('PUT', '/api/internal/snapshot', {'revision': 2, 'baseRevision': 1, 'timeZone': 'Europe/Moscow', 'lessons': rows[:-1], 'groups': ['Тест группа без занятий'], 'notice': 'Новая версия'}, internal=True)
        time.sleep(.5)
    finally:
        stop.set()
    for future in readers:
        future.result()
assert observations and search(query='Тест атомарности')['total'] == 0
assert request('GET', '/api/public/notice')['notice'] == 'Новая версия'
assert search()['total'] == SNAPSHOT_ROWS - 1
print(json.dumps({'syntheticLessons': SNAPSHOT_ROWS, 'initialPublishSeconds': write_seconds, 'averageFilteredSearchSeconds': read_seconds, 'concurrentReads': len(observations), 'newRevision': 2, 'correctness': 'passed'}, ensure_ascii=False), flush=True)
