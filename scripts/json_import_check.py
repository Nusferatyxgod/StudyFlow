"""Проверка JSON API на изолированном стенде, без изменения справочников и публикации."""
import hashlib
import io
import json
import os
import sys
import time
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

base=os.environ.get('STUDYFLOW_URL','http://localhost:8080')
folder=Path(sys.argv[1] if len(sys.argv)>1 else '/tmp/studyflow-import-test.zip.json-folder')

def call(method,path,body=None,token=None,content_type='application/json',expected=200,raw=False):
    headers={'Content-Type':content_type}
    if token:headers['Authorization']='Bearer '+token
    if body is not None and not isinstance(body,bytes):body=json.dumps(body).encode()
    req=urllib.request.Request(base+path,body,headers,method=method)
    # В полном CI много последовательных входов с одного адреса nginx.
    # Повторяется только успешный тестовый вход при 429, не операции импорта.
    deadline=time.monotonic()+65
    waiting=False
    while True:
        try:
            with urllib.request.urlopen(req,timeout=180) as r:status,data=r.status,r.read()
        except urllib.error.HTTPError as e:status,data=e.code,e.read()
        if method!='POST' or path!='/api/auth/login' or expected!=200 or status!=429 or time.monotonic()>=deadline:break
        if not waiting:
            print('Ожидание окончания минутного лимита тестовых входов (HTTP 429)',flush=True)
            waiting=True
        time.sleep(1)
    assert status==expected,(path,status,data[:500])
    return data if raw else json.loads(data) if data else None

def multipart(files):
    boundary='StudyFlowJsonBoundary42'
    body=bytearray()
    for name,data in sorted(files.items()):
        body.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="{name}"\r\nContent-Type: application/octet-stream\r\n\r\n'.encode())
        body.extend(data);body.extend(b'\r\n')
    body.extend(f'--{boundary}--\r\n'.encode())
    return bytes(body),'multipart/form-data; boundary='+boundary

token=call('POST','/api/auth/login',{'login':'dispatcher','password':os.environ['DISPATCHER_PASSWORD']})['token']
student=call('POST','/api/auth/login',{'login':'student','password':os.environ['STUDENT_PASSWORD']})['token']
files={p.relative_to(folder).as_posix():p.read_bytes() for p in folder.rglob('*') if p.is_file()}
body,kind=multipart(files)
call('POST','/api/planning/imports/json/preview',body,student,kind,403)
catalog_before=call('GET','/api/catalog/snapshot',token=token)
manual_before=call('GET','/api/planning/lessons',token=token)
public_before=call('GET','/api/public/version')
preview=call('POST','/api/planning/imports/json/preview',body,token,kind)
assert preview['state']=='preview' and preview['metadata']['sourceFormat']=='json-folder'
expected=json.loads(files['lessons.json'])['items']
assert preview['report']['sourceRows']==len(expected)
repeat_body,repeat_kind=multipart(dict(reversed(list(files.items()))))
repeat=call('POST','/api/planning/imports/json/preview',repeat_body,token,repeat_kind)
assert repeat['id']==preview['id'],'Повтор создал второй импорт'
root='/api/planning/imports/'+preview['id']
call('GET',root+'/archive',token=student,expected=403)
archive=call('GET',root+'/archive',token=dispatcher,raw=True)
assert hashlib.sha256(archive).hexdigest().upper()==preview['hash']
with zipfile.ZipFile(io.BytesIO(archive)) as z:
    assert set(z.namelist())==set(files)
    for name,data in files.items():assert z.read(name)==data,name
bad=files.copy(); bad['lessons.json']=b'{}'
bad_body,bad_type=multipart(bad)
call('POST','/api/planning/imports/json/preview',bad_body,token,bad_type,400)
call('GET',root+'/lessons?page=1',token=student,expected=403)
rows=call('GET',root+'/lessons?page=1',token=dispatcher)
expected_by_id={row['id']:row for row in expected}
original=rows['lessons'][0]['source']
assert original==expected_by_id[original['id']],'Потеряны исходные поля'
confirmed=call('POST',root+'/confirm',{'version':preview['version'],'name':'JSON API проверка','streamKeys':[]},token)
assert confirmed['state']=='draft' and confirmed['report']['sourceRows']==len(expected)
call('POST',root+'/confirm',{'version':preview['version'],'name':'Устаревшее подтверждение','streamKeys':[]},token,expected=409)
assert catalog_before==call('GET','/api/catalog/snapshot',token=token)
assert manual_before==call('GET','/api/planning/lessons',token=token)
assert public_before==call('GET','/api/public/version')
print(json.dumps({'id':preview['id'],'sourceRows':len(expected),'groups':preview['report']['groups'],'subgroupRows':preview['report']['subgroupRows'],'emptyGroups':preview['report']['emptyGroups'],'sourceFiles':len(files)},ensure_ascii=False))
print('JSON API: права, предпросмотр, повтор, сохранение байтов, подтверждение и изоляция проверены.')
