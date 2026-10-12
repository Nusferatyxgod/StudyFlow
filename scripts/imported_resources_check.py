"""Назначения одной импортированной пары. Только отдельный тестовый стенд."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
from pathlib import Path
import sys
import time
import urllib.request
import urllib.error

base = os.environ.get('STUDYFLOW_URL', 'http://localhost:8080')
folder = Path(sys.argv[1] if len(sys.argv)>1 else '/tmp/studyflow-import-test.zip.json-folder')
def call(method, path, body=None, token=None, expected=200, content_type='application/json'):
    headers={'Content-Type':content_type}
    if token: headers['Authorization']='Bearer '+token
    data=body if isinstance(body,bytes) else None if body is None else json.dumps(body).encode()
    deadline=time.monotonic()+65
    while True:
        try:
            with urllib.request.urlopen(urllib.request.Request(base+path,data,headers,method=method),timeout=120) as response: status,result=response.status,response.read()
        except urllib.error.HTTPError as error: status,result=error.code,error.read()
        if path=='/api/auth/login' and status==429 and time.monotonic()<deadline: time.sleep(2); continue
        break
    assert status in (expected if isinstance(expected,tuple) else (expected,)),(path,status,result[:500])
    return json.loads(result) if result and 'json' in (response.headers.get('Content-Type','') if status<400 else 'json') else result

token=call('POST','/api/auth/login',dict(login='dispatcher',password=os.environ['DISPATCHER_PASSWORD']))['token']
student=call('POST','/api/auth/login',dict(login='student',password=os.environ['STUDENT_PASSWORD']))['token']
public_before=call('GET','/api/public/version')
subject=call('POST','/api/catalog/subjects',dict(name='Ресурсы — дисциплина'),token,201)
def create(kind, **body): return call('POST','/api/catalog/'+kind,body,token,201)
groups=[create('groups',name='Ресурсы — группа '+str(i),studentCount=count) for i,count in [(1,20),(2,15)]]
teacher=create('teachers',name='Ресурсы — исходный',subjectIds=[subject['id']])
replacement=create('teachers',name='Ресурсы — новый',subjectIds=[subject['id']])
unqualified=create('teachers',name='Ресурсы — не закреплён',subjectIds=[])
room=create('rooms',name='Ресурсы — исходная',capacity=60,roomType='Лекционная')
replacement_room=create('rooms',name='Ресурсы — новая',capacity=40,roomType='Лекционная')
small=create('rooms',name='Ресурсы — малая',capacity=30,roomType='Лекционная')
files={p.relative_to(folder).as_posix():p.read_bytes() for p in folder.rglob('*') if p.is_file()}
for name in list(files):
    if name.startswith('raw/'): continue
    doc=json.loads(files[name]);doc['datasetId']='test-imported-resources'
    if name=='groups.json':
        for i,item in enumerate(doc['items']): item['name']=groups[i]['name']
    if name=='subjects.json': doc['items'][0]['name']=subject['name']
    if name=='teachers.json': doc['items'][0]['displayName']=teacher['name']
    if name=='rooms.json': doc['items'][0]['label']=room['name']
    files[name]=json.dumps(doc,ensure_ascii=False).encode()
manifest=json.loads(files['manifest.json'])
for entry in manifest['files']: entry['sha256']=hashlib.sha256(files[entry['path']]).hexdigest()
files['manifest.json']=json.dumps(manifest).encode()
boundary='StudyFlowImportedResources'
body=b''.join(f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="{name}"\r\n\r\n'.encode()+data+b'\r\n' for name,data in files.items())+f'--{boundary}--\r\n'.encode()
view=call('POST','/api/planning/imports/json/preview',body,token,content_type='multipart/form-data; boundary='+boundary)
root='/api/planning/imports/'+view['id']
lookup={e['name']:e['id'] for e in groups+[subject,teacher,room]}
for mapping in view['report']['mappings']:
    if mapping['label'] in lookup:
        view=call('PUT',root+'/mapping',dict(version=view['version'],key=mapping['key'],catalogId=lookup[mapping['label']]),token)
view=call('POST',root+'/confirm',dict(version=view['version'],name='Ресурсы API проверка',streamKeys=[view['report']['streamCandidates'][0]['key']]),token)
rows=call('GET',root+'/lessons',token=token)['lessons']; first=rows[0]; other=rows[1]
original=call('GET',root+'/archive',token=token)
edit=dict(first,version=view['version'],teacherId=replacement['id'],roomId=replacement_room['id'])
endpoint=root+'/lessons/'+str(first['id'])
call('PUT',endpoint,edit,student,403)
call('PUT',endpoint,{**edit,'teacherId':unqualified['id']},token,400)
call('PUT',endpoint,{**edit,'roomId':small['id']},token,400)
call('PUT',endpoint,{**edit,'teacherId':2147483647},token,400)
assert call('GET',root,token=token)['version']==view['version']
with ThreadPoolExecutor(max_workers=2) as pool:
    results=list(pool.map(lambda _:call('PUT',endpoint,edit,token,(200,409)),range(2)))
assert sum('version' in r for r in results)==1
view=next(r for r in results if 'version' in r)
rows=call('GET',root+'/lessons',token=token)['lessons']; assigned=next(r for r in rows if r['id']==first['id'])
assert assigned['teacher']==replacement['name'] and assigned['room']==replacement_room['name']
assert assigned['source']==first['source'] and assigned['sourceIndices']==first['sourceIndices'] and assigned['sourceTeacherId']==first['sourceTeacherId']
assert next(r for r in rows if r['id']==other['id'])==other
assert call('GET',root+'/archive',token=token)==original and call('GET','/api/public/version')==public_before
plan=call('POST',root+'/publication-preview',dict(version=view['version'],lessonIds=[first['id']]),token)
assert plan['added']==1
call('POST',root+'/publication-plans/'+plan['id']+'/confirm',dict(acknowledgeSourceWarnings=True),token)
print('Назначения API: права, квалификация, вместимость потока, конкуренция, исходники и изоляция проверены.')
