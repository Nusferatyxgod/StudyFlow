"""Связь сохранённого JSON-снимка с Catalog и независимый публичный поиск."""
import base64
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

base = os.environ.get('STUDYFLOW_URL', 'http://localhost:8080')
folder = Path(sys.argv[1] if len(sys.argv) > 1 else '/tmp/studyflow-import-test.zip.json-folder')

def call(method, path, body=None, token=None, content_type='application/json', expected=200):
    headers = {'Content-Type': content_type}
    if token: headers['Authorization'] = 'Bearer ' + token
    if body is not None and not isinstance(body, bytes): body = json.dumps(body).encode()
    try:
        with urllib.request.urlopen(urllib.request.Request(base + path, body, headers, method=method), timeout=180) as response:
            status, data = response.status, response.read()
    except urllib.error.HTTPError as error: status, data = error.code, error.read()
    assert status == expected, (path, status, data[:500])
    return json.loads(data) if data else None

token = call('POST', '/api/auth/login', {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})['token']
student = call('POST', '/api/auth/login', {'login': 'student', 'password': os.environ['STUDENT_PASSWORD']})['token']
draft = next(d for d in call('GET', '/api/planning/imports', token=token) if d['name'] == 'JSON API проверка')
root = '/api/planning/imports/' + draft['id']
before_public = call('GET', '/api/public/version')
before_manual = call('GET', '/api/planning/lessons', token=token)
call('POST', root + '/catalog-files', token=student, expected=403)
files = {f['name']: base64.b64decode(f['content']) for f in call('POST', root + '/catalog-files', token=token)}
assert set(files) == {'groups.json', 'teachers.json', 'subjects.json', 'rooms.json'}
for name, data in files.items(): assert data == (folder / name).read_bytes(), name
catalog = call('GET', '/api/catalog/snapshot', token=token)
choices = {}
for filename, data in files.items():
    kind = filename.removesuffix('.json')
    for item in json.loads(data)['items']:
        name = item.get('displayName', item.get('label', item.get('name')))
        matches = [entry for entry in catalog[kind] if entry['name'] == name]
        assert len(matches) <= 1
        if matches: choices[kind + ':' + item['id']] = matches[0]['id']

def preview():
    boundary = 'StudyFlowSavedCatalog42'
    body = bytearray()
    for key, value in [('namespace', 'linked-json-test'), ('choices', json.dumps(choices))]:
        body.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n'.encode())
    for name, data in files.items():
        body.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="{name}"\r\nContent-Type: application/json\r\n\r\n'.encode())
        body.extend(data); body.extend(b'\r\n')
    body.extend(f'--{boundary}--\r\n'.encode())
    return call('POST', '/api/catalog/imports/preview', bytes(body), token, 'multipart/form-data; boundary=' + boundary)

plan = preview()
assert plan['conflicts'] == 0, plan
call('POST', '/api/catalog/imports/' + plan['id'] + '/confirm', token=token)
snapshot = call('GET', '/api/catalog/snapshot', token=token)
linked = call('GET', root, token=token)
assert linked['report']['unmapped'] == 0 and linked['report']['ambiguous'] == 0
for row in plan['rows']:
    entries = [entry for entry in snapshot[row['kind']] if row['externalId'] in entry['sourceIds']]
    assert len(entries) == 1, row['externalId']

# Новое имя Catalog не должно разорвать связь по исходному ID.
teacher = next(e for e in snapshot['teachers'] if 'teacher:two' in e['sourceIds'])
teacher['name'] = 'Уточнённое имя преподавателя'
call('PUT', '/api/catalog/teachers/' + str(teacher['id']), teacher, token)
mapping = next(m for m in call('GET', root, token=token)['report']['mappings'] if m['key'] == 'teachers:source:teacher:two')
assert mapping['catalogId'] == teacher['id'] and mapping['status'] == 'matched'
assert before_public == call('GET', '/api/public/version')
assert before_manual == call('GET', '/api/planning/lessons', token=token)
assert {f['name']: base64.b64decode(f['content']) for f in call('POST', root + '/catalog-files', token=token)} == files

all_rows = call('GET', '/api/public/search?kind=groups')['lessons']
assert len(all_rows) > 0
for kind in ['groups', 'teachers', 'rooms']:
    names = call('GET', '/api/public/resources?kind=' + kind)
    assert len(names) > 0
    selected = names[:2]
    params = urllib.parse.urlencode([('kind', kind)] + [('resource', name) for name in selected])
    rows = call('GET', '/api/public/search?' + params)['lessons']
    assert len({row['id'] for row in rows}) == len(rows)
    for row in rows:
        resources = [p['group'] for p in row['participants']] if kind == 'groups' and row.get('participants') else [row[{'groups': 'group', 'teachers': 'teacher', 'rooms': 'room'}[kind]]]
        assert set(resources).intersection(selected)
    query = selected[0].swapcase()
    result = call('GET', '/api/public/search?' + urllib.parse.urlencode({'kind': kind, 'q': query}))
    assert result['total'] > 0
assert call('GET', '/api/public/search?kind=groups&q=__does_not_exist__')['total'] == 0
assert call('GET', '/api/public/search?kind=groups&from=2026-10-05&to=2026-10-05')['lessons']
call('GET', '/api/public/search?kind=groups&from=2026-10-06&to=2026-10-05', expected=400)
call('GET', '/api/public/search?kind=rooms&page=-1', expected=400)
print('Сохранённые оригиналы, права, четыре справочника, ID связей, переименование и независимый поиск проверены.')
