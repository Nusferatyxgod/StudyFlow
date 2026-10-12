"""Общая занятость: настоящие БД/API. Запускать только на отдельном тестовом стенде."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
from pathlib import Path
import sys
import subprocess
import time
import urllib.request
import urllib.error

base=os.environ.get('STUDYFLOW_URL','http://localhost:8080')
folder=Path(sys.argv[1] if len(sys.argv)>1 else '/tmp/studyflow-import-test.zip.json-folder')
def call(method,path,body=None,expected=200,content_type='application/json'):
    headers={'Content-Type':content_type}
    if token: headers['Authorization']='Bearer '+token
    data=body if isinstance(body,bytes) else None if body is None else json.dumps(body).encode()
    deadline=time.monotonic()+65
    while True:
        try:
            with urllib.request.urlopen(urllib.request.Request(base+path,data,headers,method=method),timeout=120) as response: status,result=response.status,response.read()
        except urllib.error.HTTPError as error: status,result=error.code,error.read()
        if path=='/api/auth/login' and status==429 and time.monotonic()<deadline: time.sleep(2);continue
        break
    assert status in (expected if isinstance(expected,tuple) else (expected,)),(path,status,result[:700])
    return result if path.endswith('/archive') else json.loads(result) if result else None
token=None
token=call('POST','/api/auth/login',dict(login='dispatcher',password=os.environ['DISPATCHER_PASSWORD']))['token']
def create(kind,**body):return call('POST','/api/catalog/'+kind,body,201)
subject=create('subjects',name='Пакетная проверка')
teachers=[create('teachers',name='Пакетный преподаватель '+str(i),subjectIds=[subject['id']]) for i in range(3)]
rooms=[create('rooms',name='Пакетная аудитория '+str(i),capacity=60,roomType='Лекционная') for i in range(3)]
groups=[create('groups',name='Пакетная группа '+str(i),studentCount=20) for i in range(5)]
def draft(index):
    files={p.relative_to(folder).as_posix():p.read_bytes() for p in folder.rglob('*') if p.is_file()}
    for name in list(files):
        if name.startswith('raw/'):continue
        doc=json.loads(files[name]);doc['datasetId']='test-batch-'+str(index)
        if name=='groups.json':
            for i,g in enumerate(doc['items']):g['name']=groups[index*2+i]['name']
        if name=='teachers.json':doc['items'][0]['displayName']=teachers[index]['name']
        if name=='rooms.json':doc['items'][0]['label']=rooms[index]['name']
        if name=='subjects.json':doc['items'][0]['name']=subject['name']
        if name=='lessons.json':
            for i,l in enumerate(doc['items']):
                l['date']='2026-12-26'
                if i==2:l.update(startsAt='11:00',endsAt='12:30')
        files[name]=json.dumps(doc,ensure_ascii=False).encode()
    manifest=json.loads(files['manifest.json'])
    for f in manifest['files']:f['sha256']=hashlib.sha256(files[f['path']]).hexdigest()
    files['manifest.json']=json.dumps(manifest).encode()
    boundary='StudyFlowBatch'
    body=b''.join(f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="{n}"\r\n\r\n'.encode()+d+b'\r\n' for n,d in files.items())+f'--{boundary}--\r\n'.encode()
    view=call('POST','/api/planning/imports/json/preview',body,content_type='multipart/form-data; boundary='+boundary)
    root='/api/planning/imports/'+view['id']
    lookup={g['name']:g['id'] for g in groups[index*2:index*2+2]+[subject,teachers[index],rooms[index]]}
    for mapping in view['report']['mappings']:
        if mapping['label'] in lookup:view=call('PUT',root+'/mapping',dict(version=view['version'],key=mapping['key'],catalogId=lookup[mapping['label']]))
    view=call('POST',root+'/confirm',dict(version=view['version'],name='Пакетный черновик '+str(index),streamKeys=[view['report']['streamCandidates'][0]['key']]))
    return root,view

root,view=draft(0)
def page(removed=False):return call('GET',root+'/lessons'+('?removed=true' if removed else ''))
def remove(row):return call('DELETE',root+'/lessons/'+str(row['id'])+'?version='+str(page()['version']))
def restore(row,expected=200):return call('PUT',root+'/lessons/'+str(row['id'])+'/restore',dict(version=page()['version']),expected)
rows=page()['lessons'];first,third=rows
archive=call('GET',root+'/archive')
public_before=call('GET','/api/public/version')
manual=dict(groupId=groups[4]['id'],teacherId=teachers[0]['id'],subjectId=subject['id'],roomId=rooms[2]['id'],date='2026-12-26',startsAt='09:00',endsAt='10:30')
remove(first)
reservation=call('POST','/api/planning/lessons',manual)
version=page()['version']
assert 'ручной черновик' in restore(first,400)['message']
assert page()['version']==version and len(page(True)['lessons'])==1
call('DELETE','/api/planning/lessons/'+str(reservation['id']),expected=204)
restore(first)
# Восстановление не должно создавать конфликт внутри собственного черновика.
remove(third)
current=page()
call('PUT',root+'/lessons/'+str(first['id']),dict(first,version=current['version'],startsAt='11:00',endsAt='12:30'))
assert 'текущий черновик' in restore(third,400)['message']
current=page()
call('PUT',root+'/lessons/'+str(first['id']),dict(first,version=current['version']))
restore(third)
# Ограничение доступности тоже перечитывается перед восстановлением.
remove(third)
current=call('GET',root)
key=next(m['key'] for m in current['report']['mappings'] if m['kind']=='teachers' and m['label']==teachers[0]['name'])
import uuid
block=dict(id=str(uuid.uuid4()),key=key,date='2026-12-26',startsAt='11:00',endsAt='12:30',reason='Тест восстановления')
current=call('PUT',root+'/availability',dict(version=current['version'],blocks=[block]))
assert 'недоступны' in restore(third,400)['message']
call('PUT',root+'/availability',dict(version=current['version'],blocks=[]))
restore(third)
# Расчёт проверяется строго даже при сохранении исходного времени с уже существующим внешним конфликтом.
other_root,other_view=draft(1)
key=next(m['key'] for m in other_view['report']['mappings'] if m['kind']=='teachers' and m['label']==teachers[1]['name'])
call('PUT',other_root+'/mapping',dict(version=other_view['version'],key=key,catalogId=teachers[0]['id']))
before=page()
unchanged=call('POST',root+'/calculate',dict(version=before['version'],slots=[dict(startsAt='09:00',endsAt='10:30'),dict(startsAt='11:00',endsAt='12:30')]))
assert not unchanged['unplaced']
assert 'черновик' in call('POST',root+'/calculations/'+unchanged['id']+'/apply',expected=400)['message']
assert page()==before
for row in call('GET',other_root+'/lessons')['lessons']:
    version=call('GET',other_root)['version']
    call('DELETE',other_root+'/lessons/'+str(row['id'])+'?version='+str(version))
# Состояние других черновиков могло измениться после расчёта. Ни одна строка не должна примениться частично.
before=page()
calculation=call('POST',root+'/calculate',dict(version=before['version'],slots=[dict(startsAt='13:00',endsAt='14:30'),dict(startsAt='15:00',endsAt='16:30')]))
assert len(calculation['placed'])==2 and not calculation['unplaced']
reservation=call('POST','/api/planning/lessons',{**manual,'startsAt':'15:00','endsAt':'16:30'})
error=call('POST',root+'/calculations/'+calculation['id']+'/apply',expected=400)
assert 'ручной черновик' in error['message'],error
assert page()==before,'Пакет применился частично или изменил версию'
call('DELETE','/api/planning/lessons/'+str(reservation['id']),expected=204)
call('POST',root+'/calculations/'+calculation['id']+'/apply')
assert {l['startsAt'] for l in page()['lessons']}=={'13:00','15:00'}
call('POST',root+'/calculations/'+calculation['id']+'/apply',expected=409)
assert call('GET',root+'/archive')==archive and call('GET','/api/public/version')==public_before
# Собственный опубликованный снимок не мешает восстановлению той же пары.
current=page()
plan=call('POST',root+'/publication-preview',dict(version=current['version'],lessonIds=[first['id']]))
call('POST',root+'/publication-plans/'+plan['id']+'/confirm',dict(acknowledgeSourceWarnings=True))
published=call('GET','/api/public/version')
remove(first);restore(first)
assert call('GET','/api/public/version')==published
# Оставляем удалённую пару для браузерной проверки: она ещё не опубликована и не резервирует время.
remove(next(l for l in page()['lessons'] if l['id']==third['id']))
assert call('GET',root+'/archive')==archive
print('Пакетная занятость API: восстановление, свои пары, доступность, конфликт после расчёта, полный откат, повтор и собственная публикация проверены.')
