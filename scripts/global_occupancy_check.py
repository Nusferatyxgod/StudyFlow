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
    return json.loads(result) if result else None
token=None
token=call('POST','/api/auth/login',dict(login='dispatcher',password=os.environ['DISPATCHER_PASSWORD']))['token']
def create(kind,**body):return call('POST','/api/catalog/'+kind,body,201)
subject=create('subjects',name='Глобальная проверка')
teachers=[create('teachers',name='Глобальный преподаватель '+str(i),subjectIds=[subject['id']]) for i in range(3)]
rooms=[create('rooms',name='Глобальная аудитория '+str(i),capacity=60,roomType='Лекционная') for i in range(3)]
groups=[create('groups',name='Глобальная группа '+str(i),studentCount=20) for i in range(5)]
def draft(index):
    files={p.relative_to(folder).as_posix():p.read_bytes() for p in folder.rglob('*') if p.is_file()}
    for name in list(files):
        if name.startswith('raw/'):continue
        doc=json.loads(files[name]);doc['datasetId']='test-global-'+str(index)
        if name=='groups.json':
            for i,g in enumerate(doc['items']):g['name']=groups[index*2+i]['name']
        if name=='teachers.json':doc['items'][0]['displayName']=teachers[index]['name']
        if name=='rooms.json':doc['items'][0]['label']=rooms[index]['name']
        if name=='subjects.json':doc['items'][0]['name']=subject['name']
        if name=='lessons.json':
            for i,l in enumerate(doc['items']):l['date']='2026-12-20' if i<2 else '2026-12-21'
        files[name]=json.dumps(doc,ensure_ascii=False).encode()
    manifest=json.loads(files['manifest.json'])
    for f in manifest['files']:f['sha256']=hashlib.sha256(files[f['path']]).hexdigest()
    files['manifest.json']=json.dumps(manifest).encode()
    boundary='StudyFlowGlobal'
    body=b''.join(f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="{n}"\r\n\r\n'.encode()+d+b'\r\n' for n,d in files.items())+f'--{boundary}--\r\n'.encode()
    view=call('POST','/api/planning/imports/json/preview',body,content_type='multipart/form-data; boundary='+boundary)
    root='/api/planning/imports/'+view['id']
    lookup={g['name']:g['id'] for g in groups[index*2:index*2+2]+[subject,teachers[index],rooms[index]]}
    for mapping in view['report']['mappings']:
        if mapping['label'] in lookup:view=call('PUT',root+'/mapping',dict(version=view['version'],key=mapping['key'],catalogId=lookup[mapping['label']]))
    view=call('POST',root+'/confirm',dict(version=view['version'],name='Глобальный черновик '+str(index),streamKeys=[view['report']['streamCandidates'][0]['key']]))
    return root,view
first,second=draft(0),draft(1)
def edit(draft,teacher,room=None,expected=200):
    root,_=draft;page=call('GET',root+'/lessons');row=page['lessons'][0]
    body=dict(row,version=page['version'],teacherId=teacher,roomId=room)
    return call('PUT',root+'/lessons/'+str(row['id']),body,expected)
assert 'черновик' in edit(first,teachers[1]['id'],expected=400)['message']
manual=dict(groupId=groups[4]['id'],teacherId=teachers[2]['id'],subjectId=subject['id'],roomId=rooms[2]['id'],date='2026-12-20',startsAt='09:00',endsAt='10:30')
assert 'черновик' in call('POST','/api/planning/lessons',{**manual,'groupId':groups[0]['id']},409)['message']
saved=call('POST','/api/planning/lessons',manual)
assert 'ручной черновик' in edit(first,teachers[2]['id'],rooms[2]['id'],400)['message']
call('DELETE','/api/planning/lessons/'+str(saved['id']),expected=204)
with ThreadPoolExecutor(max_workers=2) as pool:
    results=list(pool.map(lambda d:edit(d,teachers[2]['id'],expected=(200,400)),[first,second]))
assert sum('version' in r for r in results)==1,'Два разных черновика заняли один слот'
winner=first if 'version' in results[0] else second;loser=second if winner==first else first
root=winner[0];page=call('GET',root+'/lessons');row=page['lessons'][0]
plan=call('POST',root+'/publication-preview',dict(version=page['version'],lessonIds=[row['id']]))
published_row=plan['changes'][0]['after'];assert published_row['teacherId']==teachers[2]['id'] and all(p['groupId']>0 for p in published_row['participants'])
call('POST',root+'/publication-plans/'+plan['id']+'/confirm',dict(acknowledgeSourceWarnings=True))
call('DELETE',root+'/lessons/'+str(row['id'])+'?version='+str(page['version']),expected=200)
assert 'опубликованное' in edit(loser,teachers[2]['id'],expected=400)['message']
call('PUT','/api/catalog/teachers/'+str(teachers[2]['id']),dict(name='Глобальный преподаватель после переименования'))
assert 'опубликованное' in edit(loser,teachers[2]['id'],expected=400)['message']
view=call('GET',root);plan=call('POST',root+'/publication-preview',dict(version=view['version'],lessonIds=[row['id']]))
call('POST',root+'/publication-plans/'+plan['id']+'/confirm',dict(acknowledgeSourceWarnings=True))
edit(loser,teachers[2]['id'])
assert 'черновик' in call('POST','/api/planning/lessons',manual,409)['message']
print('Общая занятость API: черновики, ручной редактор, гонка, опубликованное удаление, ID и переименование проверены.')

# Недоступность PublishedSchedule не должна превращаться в «свободно».
compose=['docker','compose']
if os.environ.get('STUDYFLOW_TEST_PROJECT'): compose+=['-p',os.environ['STUDYFLOW_TEST_PROJECT']]
if os.environ.get('STUDYFLOW_TEST_OVERRIDE'): compose+=['-f','compose.yaml','-f',os.environ['STUDYFLOW_TEST_OVERRIDE']]
page=call('GET',root+'/lessons');pending_row=page['lessons'][0]
view=call('PUT',root+'/lessons/'+str(pending_row['id']),dict(pending_row,version=page['version'],date='2026-12-22',teacherId=teachers[2]['id']))
plan=call('POST',root+'/publication-preview',dict(version=view['version'],lessonIds=[pending_row['id']]))
manual_before=call('GET','/api/planning/lessons')
subprocess.run(compose+['stop','published'],check=True,stdout=subprocess.DEVNULL)
try:
    call('POST','/api/planning/lessons',{**manual,'date':'2026-12-24'},503)
    assert call('GET','/api/planning/lessons')==manual_before
finally:
    subprocess.run(compose+['start','published'],check=True,stdout=subprocess.DEVNULL)
deadline=time.monotonic()+60
while True:
    try: call('GET','/api/public/version');break
    except (AssertionError,urllib.error.URLError):
        if time.monotonic()>=deadline:raise
        time.sleep(1)
# Контролируемый сбой доставки: вставляем уже зафиксированный снимок только в тестовую БД Planning.
# Confirm перечитывает PublishedSchedule до фиксации, поэтому выключение сервиса заранее не моделирует этот этап.
import uuid
plan_id=str(uuid.UUID(plan['id']))
query=f"BEGIN; INSERT INTO publications(payload) SELECT payload->'snapshot' FROM import_publication_plans WHERE id='{plan_id}'; UPDATE publications SET payload=jsonb_set(payload,'{{revision}}',to_jsonb(revision)) WHERE revision=(SELECT max(revision) FROM publications); COMMIT;"
subprocess.run(compose+['exec','-T','planning-db','psql','-U','studyflow','-d','planning','-v','ON_ERROR_STOP=1','-c',query],check=True,stdout=subprocess.DEVNULL)
call('DELETE',root+'/lessons/'+str(pending_row['id'])+'?version='+str(view['version']),expected=200)
error=call('POST','/api/planning/lessons',{**manual,'date':'2026-12-22'},409)
assert 'ожидающая публикация' in error['message'],error
pending=next(p for p in call('GET','/api/planning/publications') if not p['delivered'])
call('POST','/api/planning/publications/'+str(pending['revision'])+'/retry')
print('Недоступность публикации: 503 без записи; замороженная версия сохраняет занятость до доставки.')
