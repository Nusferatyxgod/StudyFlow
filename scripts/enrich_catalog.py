"""Точечное применение проверенных сведений через Catalog API. По умолчанию только просмотр."""
import argparse
import json
import os
from pathlib import Path
import urllib.request

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--url', default='http://localhost:8080')
parser.add_argument('--evidence', type=Path, default=Path(__file__).resolve().parents[1] / 'docs/data/dgtu-room-evidence.json')
parser.add_argument('--output', type=Path, required=True)
parser.add_argument('--apply', action='store_true')
args = parser.parse_args()
args.output.mkdir(parents=True, exist_ok=False)
token = None

def call(method, path, body=None):
    headers = {'Content-Type': 'application/json'}
    if token: headers['Authorization'] = 'Bearer ' + token
    request = urllib.request.Request(args.url + path, None if body is None else json.dumps(body).encode(), headers, method=method)
    with urllib.request.urlopen(request, timeout=120) as response:
        result = response.read()
    return json.loads(result) if result else None

token = call('POST', '/api/auth/login', {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})['token']
before = call('GET', '/api/catalog/snapshot')
public = call('GET', '/api/public/version')
manual = call('GET', '/api/planning/lessons')
def write(name, value):
    (args.output / name).write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding='utf-8')
write('before.json', before)
reference = json.loads(args.evidence.read_bytes())
equipment = {e['name']: e['id'] for e in before['equipment']}
changes, skipped = [], []
for row in reference['rooms']:
    matches = [e for e in before['rooms'] if e['name'] == row['name'] and any(s.startswith('room:dgtu:') for s in e['sourceIds'])]
    if len(matches) != 1:
        skipped.append({'room': row['name'], 'reason': 'Нет однозначной исходной привязки'}); continue
    entry = matches[0]
    old = entry.get('characteristics')
    if not old or old['status'] != 'test':
        skipped.append({'room': row['name'], 'reason': 'Сохранены ручные или подтверждённые характеристики'}); continue
    value = dict(old)
    evidence = []
    url = reference['sources'][row['source']]
    for field in ['profile', 'roomType']:
        if field in row:
            evidence.append(dict(field=field, value=row[field], sourceUrl=url, checkedOn=reference['checkedOn']))
            value['fields'] = [f for f in value['fields'] if f != field]
            if field == 'profile': value[field] = row[field]
    # Источник описывает оснащение, но не гарантирует полную инвентаризацию.
    # Удаляем только предположительно заполненные связи, ручные сохраняем.
    ids = [] if 'equipmentIds' in old['fields'] else list(entry['equipmentIds'])
    for name in row['equipment']:
        if name not in equipment:
            equipment[name] = call('POST', '/api/catalog/equipment', {'name': name})['id'] if args.apply else -len(equipment)-1
        ids.append(equipment[name])
        evidence.append(dict(field='equipmentIds', value=name, sourceUrl=url, checkedOn=reference['checkedOn']))
    value['evidence'] = evidence
    value['computerCount'] = None
    value['fields'] = [f for f in value['fields'] if f not in ['equipmentIds', 'equipmentKnown', 'computerCount']]
    value['reason'] = 'Вместимость остаётся предположительной. Назначение и перечисленное оборудование уточнены по открытым сведениям ДГТУ; перечень не гарантирует полноту.'
    body = {k: entry[k] for k in ['name', 'capacity', 'roomType', 'equipmentKnown', 'equipmentIds']}
    body.update(equipmentIds=sorted(set(ids)), equipmentKnown=False)
    if 'roomType' in row: body['roomType'] = row['roomType']
    if value == old and all(body[k] == entry[k] for k in body): continue
    changes.append(dict(room=entry['name'], id=entry['id'], body=body, characteristics=value))
    if args.apply:
        call('PUT', f'/api/catalog/rooms/{entry["id"]}', body)
        call('PUT', f'/api/catalog/rooms/{entry["id"]}/characteristics', value)
write('report.json', dict(applied=args.apply, changes=changes, skipped=skipped, publication=public))
assert public == call('GET', '/api/public/version'), 'Изменилась публикация'
assert manual == call('GET', '/api/planning/lessons'), 'Изменился ручной черновик'
write('after.json', call('GET', '/api/catalog/snapshot'))
print(json.dumps(dict(applied=args.apply, changed=len(changes), skipped=len(skipped)), ensure_ascii=False))
