"""Публикация импортированного снимка на изолированном тестовом стенде."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

base = os.environ.get('STUDYFLOW_URL', 'http://localhost:8080')
folder = Path(sys.argv[1] if len(sys.argv) > 1 else '/tmp/studyflow-import-test.zip.json-folder')
def call(method, path, body=None, token=None, kind='application/json', expected=200):
    headers = {'Content-Type': kind}
    if token: headers['Authorization'] = 'Bearer ' + token
    if body is not None and not isinstance(body, bytes): body = json.dumps(body).encode()
    deadline = time.monotonic() + 65
    while True:
        try:
            with urllib.request.urlopen(urllib.request.Request(base + path, body, headers, method=method), timeout=180) as response:
                status, data = response.status, response.read()
        except urllib.error.HTTPError as error: status, data = error.code, error.read()
        # В общей CI-последовательности много входов; рабочий лимит Identity сохраняется.
        if path == '/api/auth/login' and status == 429 and time.monotonic() < deadline:
            time.sleep(2)
            continue
        break
    assert status in (expected if isinstance(expected, tuple) else (expected,)), (path, status, data[:1000])
    return json.loads(data) if data else None
token = call('POST', '/api/auth/login', {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})['token']
student = call('POST', '/api/auth/login', {'login': 'student', 'password': os.environ['STUDENT_PASSWORD']})['token']
assert call('GET', '/api/public/version')['revision'] > 0, 'Сначала выполните проверку ручной публикации, как в smoke.sh'
before = {group: call('GET', '/api/public/schedule?group=' + urllib.parse.quote(group)) for group in call('GET', '/api/public/groups')}
files = {p.relative_to(folder).as_posix(): p.read_bytes() for p in folder.rglob('*') if p.is_file()}
for name in list(files):
    if name.startswith('raw/'): continue
    item = json.loads(files[name]); item['datasetId'] = 'test-publication'
    if name == 'groups.json':
        for i, group in enumerate(item['items']): group['name'] = 'Импорт-группа-' + str(i + 1)
    # Отдельные даты: другие подтверждённые импорты теперь резервируют общие ресурсы.
    if name == 'lessons.json':
        for lesson in item['items']: lesson['date'] = '2026-11-10' if lesson['date'] == '2026-10-05' else '2026-11-11'
    files[name] = json.dumps(item, ensure_ascii=False).encode()
manifest = json.loads(files['manifest.json'])
for entry in manifest['files']: entry['sha256'] = hashlib.sha256(files[entry['path']]).hexdigest()
files['manifest.json'] = json.dumps(manifest).encode()
boundary = 'StudyFlowPublicationBoundary'
body = bytearray()
for name, data in sorted(files.items()):
    body.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="{name}"\r\n\r\n'.encode()); body.extend(data); body.extend(b'\r\n')
body.extend(f'--{boundary}--\r\n'.encode())
view = call('POST', '/api/planning/imports/json/preview', bytes(body), token, 'multipart/form-data; boundary=' + boundary)
root = '/api/planning/imports/' + view['id']
assert view['state'] == 'preview', 'Запускайте проверку на новом изолированном стенде'
view = call('POST', root + '/confirm', {'version': view['version'], 'name': 'Публикация API проверка', 'streamKeys': [view['report']['streamCandidates'][0]['key']]}, token)
call('POST', root + '/publication-preview', {'version': view['version']}, student, expected=403)
plan = call('POST', root + '/publication-preview', {'version': view['version']}, token)
assert plan['added'] == 2 and plan['changed'] == plan['removed'] == 0
confirm = root + '/publication-plans/' + plan['id'] + '/confirm'
call('POST', confirm, {'acknowledgeSourceWarnings': False}, token, expected=400)
# Новая запись справочника после просмотра меняет автоматическое сопоставление.
assert any(p['group'] == 'Импорт-группа-1' and p.get('groupId') is None
           for change in plan['changes'] for p in change['after']['participants'])
revision_before = call('GET', '/api/public/version')['revision']
call('POST', '/api/catalog/groups', {'name': 'Импорт-группа-1'}, token, expected=201)
call('POST', confirm, {'acknowledgeSourceWarnings': True}, token, expected=409)
assert call('GET', '/api/public/version')['revision'] == revision_before
plan = call('POST', root + '/publication-preview', {'version': view['version']}, token)
assert any(p['group'] == 'Импорт-группа-1' and p.get('groupId') is not None
           for change in plan['changes'] for p in change['after']['participants'])
confirm = root + '/publication-plans/' + plan['id'] + '/confirm'
first = call('POST', confirm, {'acknowledgeSourceWarnings': True}, token)
assert call('POST', confirm, {'acknowledgeSourceWarnings': True}, token)['revision'] == first['revision']
assert call('GET', '/api/public/notice')['notice']
for group, rows in before.items(): assert call('GET', '/api/public/schedule?group=' + urllib.parse.quote(group)) == rows, group
one = call('GET', '/api/public/schedule?group=' + urllib.parse.quote('Импорт-группа-1'))
two = call('GET', '/api/public/schedule?group=' + urllib.parse.quote('Импорт-группа-2'))
assert len(one) == 2 and len(two) == 1 and one[0]['id'] == two[0]['id'] and len(one[0]['participants']) == 2
assert one[1]['participants'][0]['subgroup'] == 1 and one[0]['kind'] == 'Лек' and one[0]['weekType']
old_plan = call('POST', root + '/publication-preview', {'version': view['version']}, token)
rows = call('GET', root + '/lessons?page=1', token=token)['lessons']
row = rows[0]
edit = {'version': view['version'], 'date': row['date'], 'startsAt': '11:00', 'endsAt': '12:30', 'kind': row['kind'], 'participants': row['participants']}
view = call('PUT', root + '/lessons/' + str(row['id']), edit, token)
call('POST', root + '/publication-plans/' + old_plan['id'] + '/confirm', {'acknowledgeSourceWarnings': True}, token, expected=409)
plan = call('POST', root + '/publication-preview', {'version': view['version']}, token)
assert plan['changed'] == 1 and plan['unchanged'] == 1 and plan['added'] == plan['removed'] == 0
competing = call('POST', root + '/publication-preview', {'version': view['version']}, token)
call('POST', root + '/publication-plans/' + plan['id'] + '/confirm', {'acknowledgeSourceWarnings': True}, token)
call('POST', root + '/publication-plans/' + competing['id'] + '/confirm', {'acknowledgeSourceWarnings': True}, token, expected=409)
updated = call('GET', '/api/public/schedule?group=' + urllib.parse.quote('Импорт-группа-1'))
assert updated[0]['id'] == one[0]['id'] and updated[0]['startsAt'] == '11:00' and updated[1] == one[1]
assert call('GET', '/api/public/schedule?group=' + urllib.parse.quote('Импорт-группа-2'))[0]['startsAt'] == '11:00'
for group, rows in before.items(): assert call('GET', '/api/public/schedule?group=' + urllib.parse.quote(group)) == rows
call('POST', '/api/planning/publish', token=token, expected=409)
published = os.environ.get('PUBLISHED_URL', 'http://localhost:5103')
current = call('GET', '/api/public/version')['revision']
request = urllib.request.Request(published + '/api/internal/snapshot', json.dumps({'revision': current + 1, 'timeZone': 'Europe/Moscow', 'lessons': [], 'baseRevision': current - 1}).encode(), {'Content-Type': 'application/json', 'X-Publish-Key': os.environ['PUBLICATION_KEY']}, method='PUT')
try:
    urllib.request.urlopen(request, timeout=30)
    raise AssertionError('Получатель принял устаревшую базовую версию')
except urllib.error.HTTPError as error: assert error.code == 409
assert call('GET', '/api/public/version')['revision'] == current
# Две правки в одном черновике: публикуется только явно выбранная.
def public_rows():
    return call('GET', '/api/public/schedule?group=' + urllib.parse.quote('Импорт-группа-1'))
def archive_hash():
    request = urllib.request.Request(base + root + '/archive', headers={'Authorization': 'Bearer ' + token})
    with urllib.request.urlopen(request, timeout=30) as response:
        return hashlib.sha256(response.read()).hexdigest()
original_hash = archive_hash()
page = call('GET', root + '/lessons?page=1', token=token)
a, b = page['lessons']
view = call('PUT', root + '/lessons/' + str(a['id']), {**a, 'version': page['version'], 'startsAt': '12:00', 'endsAt': '13:30'}, token)
view = call('PUT', root + '/lessons/' + str(b['id']), {**b, 'version': view['version'], 'startsAt': '14:00', 'endsAt': '15:30'}, token)
assert public_rows() == updated, 'Редактирование опубликовалось автоматически'
for ids in ([], [a['id'], a['id']], [-1], [2147483647]):
    call('POST', root + '/publication-preview', {'version': view['version'], 'lessonIds': ids}, token, expected=400)
plan = call('POST', root + '/publication-preview', {'version': view['version'], 'lessonIds': [a['id']]}, token)
assert plan['changed'] == 1 and plan['unchanged'] == 0 and plan['lessonIds'] == [a['id']]
call('POST', root + '/publication-plans/' + plan['id'] + '/confirm', {'acknowledgeSourceWarnings': True}, token)
partial = public_rows()
assert next(x for x in partial if x['id'] == updated[0]['id'])['startsAt'] == '12:00'
assert next(x for x in partial if x['id'] == updated[1]['id']) == updated[1], 'Невыбранная правка опубликована'
stale_plan = call('POST', root + '/publication-preview', {'version': view['version'], 'lessonIds': [b['id']]}, token)
version = view['version']
delete_path = root + '/lessons/' + str(b['id']) + '?version=' + str(version)
call('DELETE', delete_path, token=student, expected=403)
call('DELETE', root + '/lessons/2147483647?version=' + str(version), token=token, expected=400)
with ThreadPoolExecutor(max_workers=2) as pool:
    attempts = list(pool.map(lambda _: call('DELETE', delete_path, token=token, expected=(200, 409)), range(2)))
assert sum('version' in item for item in attempts) == 1, 'Параллельное удаление не защищено'
view = next(item for item in attempts if 'version' in item)
assert view['removedLessons'] == 1 and view['report']['lessons'] == 1 and view['report']['sourceRows'] == 3
assert public_rows() == partial, 'Удаление черновика изменило публичные пары'
call('POST', root + '/publication-plans/' + stale_plan['id'] + '/confirm', {'acknowledgeSourceWarnings': True}, token, expected=409)
# Удалённая проекция и неизменный исходник переживают перезапуск Planning.
subprocess.run(['docker', 'compose', 'restart', 'planning'], check=True)
deadline = time.monotonic() + 65
while True:
    try:
        call('GET', '/api/planning/imports', token=token)
        break
    except (AssertionError, urllib.error.URLError):
        if time.monotonic() >= deadline: raise
        time.sleep(1)
view = call('GET', root, token=token)
removed_page = call('GET', root + '/lessons?removed=true&page=1', token=token)
assert removed_page['total'] == 1 and removed_page['lessons'][0]['id'] == b['id'] and removed_page['removed']
assert call('GET', root + '/lessons?page=1', token=token)['total'] == 1
assert archive_hash() == original_hash
plan = call('POST', root + '/publication-preview', {'version': view['version'], 'lessonIds': [b['id']]}, token)
assert plan['removed'] == 1 and plan['changed'] == plan['added'] == 0
call('POST', root + '/publication-plans/' + plan['id'] + '/confirm', {'acknowledgeSourceWarnings': True}, token)
remaining = public_rows()
assert len(remaining) == 1 and remaining[0] == partial[0], 'Удаление затронуло другую пару'
restore = root + '/lessons/' + str(b['id']) + '/restore'
call('PUT', restore, {'version': view['version']}, student, expected=403)
call('PUT', restore, {'version': version}, token, expected=409)
view = call('PUT', restore, {'version': view['version']}, token)
assert view['removedLessons'] == 0 and call('GET', root + '/lessons?page=1', token=token)['total'] == 2
assert public_rows() == remaining, 'Восстановление опубликовалось автоматически'
plan = call('POST', root + '/publication-preview', {'version': view['version'], 'lessonIds': [b['id']]}, token)
assert plan['added'] == 1 and plan['changed'] == plan['removed'] == 0
call('POST', root + '/publication-plans/' + plan['id'] + '/confirm', {'acknowledgeSourceWarnings': True}, token)
assert len(public_rows()) == 2 and any(x['startsAt'] == '14:00' and x['participants'][0]['subgroup'] == 1 for x in public_rows())
assert archive_hash() == original_hash
for group, rows in before.items(): assert call('GET', '/api/public/schedule?group=' + urllib.parse.quote(group)) == rows
print('Выборочная публикация API: две независимые правки, сохранность невыбранной пары, права, параллельное удаление, восстановление, версии и исходник после перезапуска проверены.')
print('Публикация API: права, подтверждение, повтор, поток, подгруппа, устаревший просмотр, точечная правка и сохранность остальных групп проверены.')
