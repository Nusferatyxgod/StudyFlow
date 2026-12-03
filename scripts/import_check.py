"""Проверка импорта через nginx с настоящими Planning, Identity, Catalog и PostgreSQL."""
import concurrent.futures
import hashlib
import io
import json
import os
from pathlib import Path
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile

BASE = os.environ.get('STUDYFLOW_URL', 'http://localhost:8080')

def request(method, path, data=None, token=None, expected=200, binary=False, content_type=None):
    headers = {'Content-Type': content_type or ('application/zip' if binary else 'application/json')}
    if token:
        headers['Authorization'] = 'Bearer ' + token
    body = data if binary else None if data is None else json.dumps(data).encode()
    req = urllib.request.Request(BASE + path, body, headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=120) as response:
            status, content = response.status, response.read()
    except urllib.error.HTTPError as error:
        status, content = error.code, error.read()
    assert status == expected, (method, path, status, expected, content[:1000])
    return content if binary else json.loads(content) if content else None

def login(name):
    return request('POST', '/api/auth/login', {'login': name, 'password': os.environ[name.upper() + '_PASSWORD']})['token']

dispatcher, student = login('dispatcher'), login('student')
folder = Path(os.environ.get('DRAFT_IMPORT_FOLDER', '/tmp/studyflow-import-test.zip.json-draft-api'))
files = {p.relative_to(folder).as_posix():p.read_bytes() for p in folder.rglob('*') if p.is_file()}
import uuid
dataset_id='draft-api-'+str(uuid.uuid4())
for name in files:
    if not name.startswith('raw/'):
        value=json.loads(files[name]);value['datasetId']=dataset_id
        if name=='lessons.json':
            for lesson in value['items']: lesson['date']='2026-11-20' if lesson['date']=='2026-10-05' else '2026-11-21'
        files[name]=json.dumps(value).encode()
manifest=json.loads(files['manifest.json'])
manifest['datasetId']=dataset_id
for entry in manifest['files']:entry['sha256']=hashlib.sha256(files[entry['path']]).hexdigest()
files['manifest.json']=json.dumps(manifest).encode()

def preview_files(files, token, expected=200):
    boundary='StudyFlowDraftJson'
    body=bytearray()
    for name,data in sorted(files.items()):
        body.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="{name}"\r\n\r\n'.encode());body.extend(data);body.extend(b'\r\n')
    body.extend(f'--{boundary}--\r\n'.encode())
    result=request('POST','/api/planning/imports/json/preview',bytes(body),token,expected,binary=True,content_type='multipart/form-data; boundary='+boundary)
    return json.loads(result) if result else None
request('GET', '/api/planning/imports', expected=401)
request('POST', '/api/planning/imports/preview', b'old zip', dispatcher, 410, binary=True)
preview_files(files, student, 403)
bad=files.copy();bad['raw/test.json']=b'{}';preview_files(bad,dispatcher,400)
manual_before = request('GET', '/api/planning/lessons', token=dispatcher)
public_before = request('GET', '/api/public/version')
catalog_before = request('GET', '/api/catalog/snapshot', token=dispatcher)
preview = preview_files(files,dispatcher)
assert preview['state'] == 'preview' and preview['report']['sourceRows'] == 3
assert preview['report']['subgroupRows'] == 1 and preview['report']['replacements'] == 1
assert len(preview['report']['streamCandidates']) == 1
root = '/api/planning/imports/' + preview['id']
repeat = preview_files(files,dispatcher)
assert repeat['id'] == preview['id'], 'Повтор загрузки создал второй импорт'
request('GET', root + '/archive', token=student, expected=403)
archive = request('GET', root + '/archive', token=dispatcher, binary=True)
assert hashlib.sha256(archive).hexdigest().upper() == preview['hash']
with zipfile.ZipFile(io.BytesIO(archive)) as z:
    for name,data in files.items():assert z.read(name)==data
request('POST', root + '/confirm', {'version': preview['version'], 'name': 'Недопустимо', 'streamKeys': []}, student, 403)
confirmed = request('POST', root + '/confirm', {'version': preview['version'], 'name': 'Проверка импорта', 'streamKeys': [preview['report']['streamCandidates'][0]['key']]}, dispatcher)
assert confirmed['state'] == 'draft' and confirmed['report']['lessons'] == 2
assert confirmed['report']['conflictCount'] == 0
assert sum(w['minutes'] for w in confirmed['workload']['teachers']) == 180
request('GET', root + '/lessons?page=1', token=student, expected=403)
lessons = request('GET', root + '/lessons?page=1', token=dispatcher)
assert lessons['total'] == 2 and len(lessons['lessons'][0]['participants']) == 2
assert lessons['lessons'][0]['sourceIndices'] == [0, 1]
assert request('GET', root + '/lessons?group=' + urllib.parse.quote('ИС-22'), token=dispatcher)['total'] == 1
assert request('GET', root + '/lessons?page=2', token=dispatcher)['lessons'] == []
assert request('GET', root + '/lessons?from=2026-11-21', token=dispatcher)['total'] == 1
request('GET', root + '/lessons?page=0', token=dispatcher, expected=400)
mapping = confirmed['report']['mappings'][0]
changed = request('PUT', root + '/mapping', {'version': confirmed['version'], 'key': mapping['key'], 'catalogId': None}, dispatcher)
assert next(x for x in changed['report']['mappings'] if x['key'] == mapping['key'])['catalogId'] is None
request('PUT', root + '/mapping', {'version': changed['version'], 'key': mapping['key'], 'catalogId': 999999}, dispatcher, 400)
lesson = lessons['lessons'][0]
edit = {'version': changed['version'], 'date': lesson['date'], 'startsAt': '11:00', 'endsAt': '12:30', 'kind': 'лек', 'participants': lesson['participants']}
with concurrent.futures.ThreadPoolExecutor(2) as pool:
    def concurrent_change(_):
        try:
            request('PUT', root + '/lessons/' + str(lesson['id']), edit, dispatcher)
            return 200
        except AssertionError as error:
            return error.args[0][2]
    outcomes=sorted(pool.map(concurrent_change, range(2)))
    assert outcomes == [200, 409],outcomes
current = request('GET', root, token=dispatcher)
assert current['version'] == changed['version'] + 1
assert request('GET', root + '/lessons', token=dispatcher)['lessons'][0]['startsAt'] == '11:00'
assert request('GET', root + '/archive', token=dispatcher, binary=True) == archive, 'Редактирование изменило оригинал'
request('PUT', root + '/lessons/' + str(lesson['id']), {**edit, 'version': current['version'], 'endsAt': '10:00'}, dispatcher, 400)
# Возвращаем снятое сопоставление и задаём подтверждённую вместимость в тестовом Catalog.
original_mapping = next(x for x in confirmed['report']['mappings'] if x['key'] == mapping['key'])
current = request('PUT', root + '/mapping', {'version': current['version'], 'key': mapping['key'], 'catalogId': original_mapping['catalogId']}, dispatcher)
room = catalog_before['rooms'][0]
request('PUT', '/api/catalog/rooms/' + str(room['id']), {'name': room['name'], 'capacity': 60, 'roomType': room['roomType'], 'equipmentIds': room['equipmentIds']}, dispatcher)
teacher_key = next(x['key'] for x in current['report']['mappings'] if x['kind'] == 'teachers' and x['label'] == lesson['teacher'])
import uuid
block = {'id': str(uuid.uuid4()), 'key': teacher_key, 'date': '2026-11-20', 'startsAt': '11:00', 'endsAt': '12:30', 'reason': 'Проверка недоступности'}
current = request('PUT', root + '/availability', {'version': current['version'], 'blocks': [block]}, dispatcher)
assert current['report']['issueCounts']['availability'] == 1
slots = [{'startsAt': '09:00', 'endsAt': '10:30'}, {'startsAt': '11:00', 'endsAt': '12:30'}]
request('POST', root + '/calculate', {'version': current['version'], 'slots': slots}, student, 403)
calculation = request('POST', root + '/calculate', {'version': current['version'], 'slots': slots}, dispatcher)
assert len(calculation['placed']) == 2 and not calculation['unplaced']
assert next(x for x in calculation['placed'] if x['id'] == lesson['id'])['startsAt'] == '09:00'
assert request('GET', root + '/lessons', token=dispatcher)['lessons'][0]['startsAt'] == '11:00', 'Расчёт применился автоматически'
request('PUT', '/api/catalog/rooms/' + str(room['id']), {'name': room['name'], 'capacity': 1, 'roomType': room['roomType'], 'equipmentIds': room['equipmentIds']}, dispatcher)
request('POST', root + '/calculations/' + calculation['id'] + '/apply', token=dispatcher, expected=400)
assert request('GET', root + '/lessons', token=dispatcher)['lessons'][0]['startsAt'] == '11:00', 'Изменившаяся вместимость не перепроверена'
request('PUT', '/api/catalog/rooms/' + str(room['id']), {'name': room['name'], 'capacity': 60, 'roomType': room['roomType'], 'equipmentIds': room['equipmentIds']}, dispatcher)
current = request('POST', root + '/calculations/' + calculation['id'] + '/apply', token=dispatcher)
assert request('GET', root + '/lessons', token=dispatcher)['lessons'][0]['startsAt'] == '09:00'
request('POST', root + '/calculations/' + calculation['id'] + '/apply', token=dispatcher, expected=409)
assert request('GET', root + '/archive', token=dispatcher, binary=True) == archive
# При недоступности всех слотов результат остаётся отдельным и не может удалить занятия.
block.update(startsAt='00:00', endsAt='23:59')
current = request('PUT', root + '/availability', {'version': current['version'], 'blocks': [block]}, dispatcher)
partial = request('POST', root + '/calculate', {'version': current['version'], 'slots': slots}, dispatcher)
assert partial['unplaced']
request('POST', root + '/calculations/' + partial['id'] + '/apply', token=dispatcher, expected=409)
assert request('GET', root + '/lessons', token=dispatcher)['total'] == 2
request('PUT', '/api/catalog/rooms/' + str(room['id']), {'name': room['name'], 'capacity': room['capacity'], 'roomType': room['roomType'], 'equipmentIds': room['equipmentIds']}, dispatcher)
assert request('GET', '/api/planning/lessons', token=dispatcher) == manual_before
assert request('GET', '/api/public/version') == public_before
assert request('GET', '/api/catalog/snapshot', token=dispatcher) == catalog_before
subprocess.run(['docker', 'compose', 'restart', 'planning'], check=True, stdout=subprocess.DEVNULL)
for _ in range(60):
    try:
        restored = request('GET', root, token=dispatcher)
        break
    except (OSError, AssertionError):
        time.sleep(1)
else:
    raise AssertionError('Planning не восстановился')
assert restored['version'] == current['version'] and restored['state'] == 'draft'
assert request('GET', root + '/archive', token=dispatcher, binary=True) == archive
print('Импорт: права, JSON/SHA-256, потоки, подгруппы, фильтры, сопоставления, конкурентные правки, изоляция и перезапуск — успешно.')
