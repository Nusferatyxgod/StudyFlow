"""Проверка связей и полноты Catalog по исходному набору JSON. Не изменяет данные."""
import argparse
from collections import defaultdict
import json
import os
from pathlib import Path
import re
import urllib.request

p = argparse.ArgumentParser(description=__doc__)
p.add_argument('folder', type=Path)
p.add_argument('--url', default='http://localhost:8080')
p.add_argument('--output', type=Path, required=True)
a = p.parse_args()
a.output.mkdir(parents=True, exist_ok=False)
def call(path, body=None, token=None):
    headers = {'Content-Type': 'application/json'}
    if token: headers['Authorization'] = 'Bearer ' + token
    request = urllib.request.Request(a.url + path, None if body is None else json.dumps(body).encode(), headers)
    with urllib.request.urlopen(request, timeout=120) as response: return json.load(response)
token = call('/api/auth/login', {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})['token']
snapshot = call('/api/catalog/snapshot', token=token)
source = {k: json.loads((a.folder / f'{k}.json').read_bytes())['items'] for k in ['groups', 'teachers', 'subjects', 'rooms', 'lessons']}
errors, duplicates, counts, bindings = [], {}, {}, {}
for kind in ['groups', 'teachers', 'subjects', 'rooms']:
    index, names = defaultdict(list), defaultdict(list)
    for entry in snapshot[kind]:
        names[entry['name'].strip().casefold()].append(entry['id'])
        for sid in entry['sourceIds']: index[sid].append(entry['id'])
        if not entry['name'].strip(): errors.append(dict(kind=kind, id=entry['id'], error='Пустое имя'))
    duplicates[kind] = [dict(name=n, ids=ids, needsReview=True) for n, ids in names.items() if len(ids)>1]
    missing = [r['id'] for r in source[kind] if r['id'] not in index]
    ambiguous = [sid for sid in {r['id'] for r in source[kind]} if len(index[sid])>1]
    if missing or ambiguous: errors.append(dict(kind=kind, missing=missing, ambiguous=ambiguous))
    bindings[kind] = index
    counts[kind] = dict(total=len(snapshot[kind]), source=len(source[kind]), linked=sum(r['id'] in index for r in source[kind]), assumed=sum(e.get('characteristics', {}).get('status') == 'test' for e in snapshot[kind] if e.get('characteristics')), withEvidence=sum(bool((e.get('characteristics') or {}).get('evidence')) for e in snapshot[kind]))
subjects = {e['id'] for e in snapshot['subjects']}
equipment = {e['id'] for e in snapshot['equipment']}
teachers = {e['id']: e for e in snapshot['teachers']}
for e in teachers.values():
    bad = set(e['subjectIds']) - subjects
    if bad: errors.append(dict(teacher=e['id'], missingSubjects=sorted(bad)))
for e in snapshot['rooms']:
    bad = set(e['equipmentIds']) - equipment
    if bad: errors.append(dict(room=e['id'], missingEquipment=sorted(bad)))
observed, missingLinks = set(), []
for lesson in source['lessons']:
    subject = bindings['subjects'].get(lesson['subjectId'], [])
    if len(subject) != 1: continue
    for tid in lesson.get('teacherIds') or []:
        owners = bindings['teachers'].get(tid, [])
        if len(owners) == 1:
            pair = (owners[0], subject[0]); observed.add(pair)
            if pair[1] not in teachers[pair[0]]['subjectIds']: missingLinks.append(pair)
if missingLinks: errors.append(dict(missingObservedTeacherSubjectLinks=sorted(set(missingLinks))))
unknownKinds = [dict(id=r['id'], label=r['subjectLabel']) for r in source['lessons'] if r['lessonType']['code'] is None]
credits = [r for r in unknownKinds if re.match(r'^\s*(зчО|зч)\s+', r['label'], re.I)]
report = dict(placeholderRooms=[dict(id=e['id'], name=e['name']) for e in snapshot['rooms'] if not re.search(r'[\w]', e['name'])], vacancyTeachers=[dict(id=e['id'], name=e['name']) for e in teachers.values() if re.search(r'ваканс', e['name'], re.I)], counts=counts, integrityErrors=errors, duplicateNamesForReview=duplicates, observedTeacherSubjectLinks=len(observed), unknownSourceKinds=len(unknownKinds), recognizableCredits=len(credits), unknownKinds=unknownKinds, teachersWithoutObservedLessons=[dict(id=e['id'], name=e['name']) for e in teachers.values() if any(s in bindings['teachers'] for s in e['sourceIds']) and not any(t == e['id'] for t, _ in observed)], incompleteEquipmentRooms=[e['name'] for e in snapshot['rooms'] if not e['equipmentKnown']], publication=call('/api/public/version'))
(a.output / 'snapshot.json').write_text(json.dumps(snapshot, ensure_ascii=False, indent=2), encoding='utf-8')
(a.output / 'audit.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps(dict(counts=counts, errors=len(errors), observedTeacherSubjectLinks=len(observed), duplicateTeacherNames=len(duplicates['teachers']), unknownSourceKinds=len(unknownKinds), recognizableCredits=len(credits)), ensure_ascii=False))
if errors: raise SystemExit(1)
