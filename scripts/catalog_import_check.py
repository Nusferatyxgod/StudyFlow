"""Проверка импорта справочников на изолированном стенде."""
import concurrent.futures
import io
import json
import os
import sys
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

base=os.environ.get('STUDYFLOW_URL','http://localhost:8080')
folder=Path(sys.argv[1] if len(sys.argv)>1 else '/tmp/studyflow-import-test.zip.catalog-folder')
def call(method,path,body=None,token=None,kind='application/json',expected=200,raw=False):
    headers={'Content-Type':kind}
    if token: headers['Authorization']='Bearer '+token
    if body is not None and not isinstance(body,bytes): body=json.dumps(body).encode()
    try:
        with urllib.request.urlopen(urllib.request.Request(base+path,body,headers,method=method),timeout=180) as response: status,data=response.status,response.read()
    except urllib.error.HTTPError as error: status,data=error.code,error.read()
    if expected is not None: assert status==expected,(path,status,data[:1000])
    result=data if raw else json.loads(data) if data else None
    return (status,result) if expected is None else result
token=call('POST','/api/auth/login',{'login':'dispatcher','password':os.environ['DISPATCHER_PASSWORD']})['token']
student=call('POST','/api/auth/login',{'login':'student','password':os.environ['STUDENT_PASSWORD']})['token']
files={p.name:p.read_bytes() for p in folder.iterdir() if p.is_file()}
def preview(choices=None,contents=None,namespace='catalog-api-test',user=token,expected=200):
    boundary='CatalogJsonCheckBoundary';body=bytearray()
    for name,value in {'namespace':namespace,'choices':json.dumps(choices or {})}.items():
        body.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"\r\n\r\n{value}\r\n'.encode())
    for name,value in (files if contents is None else contents).items():
        body.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="{name}"\r\n\r\n'.encode());body.extend(value);body.extend(b'\r\n')
    body.extend(f'--{boundary}--\r\n'.encode())
    return call('POST','/api/catalog/imports/preview',bytes(body),user,'multipart/form-data; boundary='+boundary,expected)
before=call('GET','/api/catalog/snapshot',token=token)
manual=call('GET','/api/planning/lessons',token=token)
public=call('GET','/api/public/version')
preview(user=student,expected=403)
plan=preview();assert plan['created']==5 and plan['conflicts']==1
root='/api/catalog/imports/'+plan['id']
call('POST',root+'/confirm',token=token,expected=409)
assert call('GET','/api/catalog/snapshot',token=token)==before
archive=call('POST',root+'/source',token=token,raw=True)
call('POST',root+'/source',token=student,expected=403)
with zipfile.ZipFile(io.BytesIO(archive)) as zipped:
    assert set(zipped.namelist())==set(files)
    for name,data in files.items(): assert zipped.read(name)==data
group=next(g for g in before['groups'] if g['name']=='ИС-21')
choices={'groups:group:existing':group['id']}
plan=preview(choices);assert plan['conflicts']==0 and plan['created']==5 and plan['updated']==1
call('POST','/api/catalog/imports/'+plan['id']+'/confirm',token=token)
call('POST','/api/catalog/imports/'+plan['id']+'/confirm',token=token)
after=call('GET','/api/catalog/snapshot',token=token)
linked_group=next(g for g in after['groups'] if g['id']==group['id'])
assert {k:v for k,v in linked_group.items() if k!='sourceIds'}=={k:v for k,v in group.items() if k!='sourceIds'}
assert 'group:existing' in linked_group['sourceIds']
new_group=next(g for g in after['groups'] if g['name']=='JSON группа')
room=next(g for g in after['rooms'] if g['name']=='JSON аудитория')
subject=next(g for g in after['subjects'] if g['name']=='JSON дисциплина')
teacher=next(g for g in after['teachers'] if g['name']=='JSON преподаватель')
equipment=next(g for g in after['equipment'] if g['name']=='JSON прибор')
assert new_group['studentCount'] is None and room['capacity'] is None and room['roomType'] is None and not room['equipmentKnown'] and subject['code'] is None
repeat=preview();assert repeat['unchanged']==6 and repeat['created']==repeat['conflicts']==0
call('PUT','/api/catalog/teachers/'+str(teacher['id']),{'name':teacher['name'],'subjectIds':[subject['id']]},token)
lesson={'groupId':new_group['id'],'teacherId':teacher['id'],'subjectId':subject['id'],'roomId':room['id'],'date':'2026-10-07','startsAt':'09:00','endsAt':'10:30','equipmentIds':[]}
blocked=call('POST','/api/planning/lessons',lesson,token,expected=409);assert 'неизвестна' in blocked['message']
call('PUT','/api/catalog/groups/'+str(new_group['id']),{'name':new_group['name'],'studentCount':22},token)
call('PUT','/api/catalog/rooms/'+str(room['id']),{'name':room['name'],'capacity':30,'roomType':'Компьютерная','equipmentKnown':False,'equipmentIds':[]},token)
lesson['equipmentIds']=[equipment['id']]
blocked=call('POST','/api/planning/lessons',lesson,token,expected=409);assert 'неизвестно' in blocked['message']
repeat=preview();assert repeat['conflicts']==0
assert next(r for r in repeat['rows'] if r['externalId']=='group:new')['input']['studentCount']==22
assert next(r for r in repeat['rows'] if r['kind']=='rooms')['input']['capacity']==30
call('PUT','/api/catalog/rooms/'+str(room['id']),{'name':room['name'],'capacity':31,'roomType':'Компьютерная','equipmentKnown':True,'equipmentIds':[equipment['id']]},token)
call('POST','/api/catalog/imports/'+repeat['id']+'/confirm',token=token,expected=409)
saved=call('POST','/api/planning/lessons',lesson,token);call('DELETE','/api/planning/lessons/'+str(saved['id']),token=token,expected=204)
payload=lambda name:json.dumps({'schemaVersion':'0.1','datasetId':'race','entityType':'equipment','items':[{'id':'race:eq','name':name}]}).encode()
race1=preview(contents={'equipment.json':payload('JSON параллельный прибор')},namespace='catalog-race')
race2=preview(contents={'equipment.json':payload('JSON параллельный прибор')},namespace='catalog-race')
with concurrent.futures.ThreadPoolExecutor(2) as executor:
    statuses=list(executor.map(lambda p:call('POST','/api/catalog/imports/'+p['id']+'/confirm',token=token,expected=None)[0],[race1,race2]))
assert sorted(statuses)==[200,409],statuses
assert sum(e['name']=='JSON параллельный прибор' for e in call('GET','/api/catalog/equipment',token=token))==1
preview(contents={'groups.json':b'{"schemaVersion":"0.1","schemaVersion":"0.2"}'},expected=400)
assert call('GET','/api/planning/lessons',token=token)==manual and call('GET','/api/public/version')==public
print('Catalog JSON API: права, просмотр, конфликты, оригиналы, подтверждение, повтор, неизвестные значения, сохранность известных данных, устаревание, конкуренция и изоляция проверены.')
