"""Публикация рассчитанного черновика без потери существующего расписания."""
import json
import os
import subprocess
import time
import uuid
import urllib.error
import urllib.parse
import urllib.request

BASE='http://localhost:8080'
def call(method,path,data=None,token=None,expected=200):
    headers={'Content-Type':'application/json'}
    if token: headers['Authorization']='Bearer '+token
    req=urllib.request.Request(BASE+path,data=None if data is None else json.dumps(data).encode(),headers=headers,method=method)
    try:
        with urllib.request.urlopen(req,timeout=30) as response: status,body=response.status,response.read()
    except urllib.error.HTTPError as error: status,body=error.code,error.read()
    assert status==expected,(method,path,status,expected,body.decode())
    return json.loads(body) if body else None

for attempt in range(35):
    try:
        token=call('POST','/api/auth/login',{'login':'dispatcher','password':os.environ['DISPATCHER_PASSWORD']})['token']
        break
    except AssertionError as error:
        if error.args[0][2]!=429 or attempt==34: raise
        time.sleep(2)
def entry(kind,name,**fields): return call('POST','/api/catalog/'+kind,{'name':name,**fields},token,201)['id']
subject=entry('subjects','Публикация расчёта',code='CALC-PUBLISH-CI')
group=entry('groups','Расчётная группа',studentCount=20)
teacher=entry('teachers','Преподаватель расчёта',subjectIds=[subject])
room=entry('rooms','Аудитория расчёта',capacity=30,roomType='Лекционная',equipmentIds=[])
calendar=call('POST','/api/planning/calendars',{'version':0,'input':{'name':'Публикация','from':'2027-06-07','to':'2027-06-08','slots':[{'weekday':1,'startsAt':'09:00','endsAt':'10:30'},{'weekday':2,'startsAt':'09:00','endsAt':'10:30'}],'excludedDates':[],'weeks':[{'start':'2027-06-07','label':'Верхняя'}]}},token)
work=call('POST','/api/planning/workload',{'version':0,'input':{'kind':'Лекция','subjectId':subject,'participants':[{'groupId':group,'subgroup':0}],'teacherIds':[teacher],'from':'2027-06-07','to':'2027-06-08','lessonCount':2,'durationMinutes':90,'equipmentIds':[],'weekLabels':['Верхняя']}},token)
result=call('POST','/api/planning/workload-calculation/preview',{'calendarId':calendar['id'],'workloadIds':[work['id']]},token)
assert len(result['placed'])==2 and not result['unplaced'],result
draft=call('POST',f"/api/planning/workload-calculation/{result['calculationId']}/apply",token=token)
preview=lambda number: call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-preview-selected",{'lessons':[{'workloadId':work['id'],'number':number}]},token)
call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-preview-selected",{'lessons':[{'workloadId':work['id'],'number':99}]},token,400)
plan=preview(1)
assert plan['added']==1 and plan['updated']==0
batch=next(x for x in call('GET','/api/planning/imports',token=token) if x['name']=='Пакетный черновик 0')
batch_rows=call('GET',f"/api/planning/imports/{batch['id']}/lessons",token=token)
batch_plan=call('POST',f"/api/planning/imports/{batch['id']}/publication-preview",{'version':batch_rows['version'],'lessonIds':[batch_rows['lessons'][0]['id']]},token)
call('POST',f"/api/planning/imports/{batch['id']}/publication-plans/{batch_plan['id']}/confirm",{'acknowledgeSourceWarnings':True},token)
call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{plan['id']}/confirm",token=token,expected=409)
plan=preview(1)
# Изменение имени ресурса после предпросмотра не должно пройти при подтверждении.
call('PUT',f'/api/catalog/teachers/{teacher}',{'name':'Переименованный преподаватель расчёта','subjectIds':[subject]},token)
call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{plan['id']}/confirm",token=token,expected=409)
call('PUT',f'/api/catalog/teachers/{teacher}',{'name':'Преподаватель расчёта','subjectIds':[subject]},token)
plan=preview(1)
block=call('POST','/api/planning/unavailability',{'version':0,'input':{'kind':'teachers','resourceId':teacher,'date':'2027-06-07','startsAt':'09:00','endsAt':'10:30','reason':'Заседание'}},token)
call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{plan['id']}/confirm",token=token,expected=409)
call('DELETE',f"/api/planning/unavailability/{block['id']}?version=1",token=token,expected=204)
group_block=call('POST','/api/planning/unavailability',{'version':0,'input':{'kind':'groups','resourceId':group,'subgroup':0,'date':'2027-06-07','startsAt':'09:00','endsAt':'10:30','reason':'Группа недоступна'}},token)
call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{plan['id']}/confirm",token=token,expected=409)
call('DELETE',f"/api/planning/unavailability/{group_block['id']}?version=1",token=token,expected=204)
before=call('GET','/api/public/schedule?group='+urllib.parse.quote('ИС-21'))
# Только на отдельном CI runner: несопоставленная пара сначала пересекается,
# а затем переносится на соседний интервал. Публикация должна отличать эти случаи.
if os.environ.get('GITHUB_ACTIONS') == 'true' and not os.environ.get('STUDYFLOW_URL'):
    synthetic_id = str(uuid.uuid4())
    unknown = {'metadata': {}, 'groups': [], 'lessons': [{'id': 1, 'date': '2027-06-07', 'startsAt': '09:00', 'endsAt': '10:30', 'subjectLabel': 'Неизвестный предмет', 'subject': 'Неизвестный предмет', 'kind': 'Лекция', 'teacher': 'Неизвестный преподаватель CI', 'room': 'Неизвестная аудитория CI', 'weekTypeId': 0, 'lessonNumber': 1, 'isReplacement': False, 'participants': [{'name': 'Неизвестная группа CI', 'subgroup': 0}], 'sourceIndices': [], 'sourceRowIds': []}], 'mappings': [], 'warnings': []}
    def db(sql):
        subprocess.run(['docker', 'compose', 'exec', '-T', 'planning-db', 'psql', '-U', 'studyflow', '-d', 'planning', '-v', 'ON_ERROR_STOP=1', '-c', sql], check=True, capture_output=True)
    db("INSERT INTO imported_drafts(id,archive_sha256,archive,payload,name,state) VALUES ('" + synthetic_id + "','" + synthetic_id + "',decode('00','hex'),$fixture$" + json.dumps(unknown, ensure_ascii=False) + "$fixture$::jsonb,'Неопознанная пара CI','draft')")
    try:
        blocked=call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{plan['id']}/confirm",token=token,expected=409)
        assert 'неоднозначные ресурсы' in blocked['message'],blocked
        db("UPDATE imported_drafts SET payload=jsonb_set(jsonb_set(payload,'{lessons,0,startsAt}',to_jsonb('10:30'::text)),'{lessons,0,endsAt}',to_jsonb('12:00'::text)) WHERE id='" + synthetic_id + "'")
        published=call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{plan['id']}/confirm",token=token)
    finally:
        db("DELETE FROM imported_drafts WHERE id='" + synthetic_id + "'")
else:
    published=call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{plan['id']}/confirm",token=token)
assert call('GET','/api/public/schedule?group='+urllib.parse.quote('ИС-21'))==before
generated=call('GET','/api/public/schedule?group='+urllib.parse.quote('Расчётная группа'))
assert len(generated)==1 and generated[0]['subject']=='Публикация расчёта' and generated[0]['kind']=='Лекция' and generated[0]['weekType']=='Верхняя',generated
assert call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{plan['id']}/confirm",token=token)['revision']==published['revision']
second=preview(2)
assert second['added']==1 and second['updated']==0 and len(second['lessons'])==1,second
call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{second['id']}/confirm",token=token)
both=call('GET','/api/public/schedule?group='+urllib.parse.quote('Расчётная группа'))
assert len(both)==2 and generated[0] in both,both
assert call('GET','/api/public/schedule?group='+urllib.parse.quote('ИС-21'))==before
lesson_path=f"/api/planning/generated-drafts/{draft['id']}/lessons/{work['id']}/1"
removed=call('DELETE',lesson_path+'?version=1',token=token)
assert removed['version']==2 and call('GET','/api/public/schedule?group='+urllib.parse.quote('Расчётная группа'))==both
remove_plan=preview(1)
assert remove_plan['removed']==1 and len(remove_plan['removedLessons'])==1,remove_plan
call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{remove_plan['id']}/confirm",token=token)
remaining=call('GET','/api/public/schedule?group='+urllib.parse.quote('Расчётная группа'))
assert len(remaining)==1 and remaining[0]['date']=='2027-06-08',remaining
manual=call('POST','/api/planning/lessons',{'groupId':group,'teacherId':teacher,'subjectId':subject,'roomId':room,'date':'2027-06-07','startsAt':'09:00','endsAt':'10:30','equipmentIds':[]},token)
call('PUT',lesson_path+'/restore',{'version':2},token,409)
call('DELETE',f"/api/planning/lessons/{manual['id']}",token=token,expected=204)
restore_block=call('POST','/api/planning/unavailability',{'version':0,'input':{'kind':'groups','resourceId':group,'subgroup':0,'date':'2027-06-07','startsAt':'09:00','endsAt':'10:30','reason':'Группа недоступна'}},token)
call('PUT',lesson_path+'/restore',{'version':2},token,409)
call('DELETE',f"/api/planning/unavailability/{restore_block['id']}?version=1",token=token,expected=204)
restored=call('PUT',lesson_path+'/restore',{'version':2},token)
assert restored['version']==3
restore_plan=preview(1)
assert restore_plan['added']==1 and restore_plan['removed']==0,restore_plan
call('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{restore_plan['id']}/confirm",token=token)
assert len(call('GET','/api/public/schedule?group='+urllib.parse.quote('Расчётная группа')))==2
assert call('GET','/api/public/schedule?group='+urllib.parse.quote('ИС-21'))==before
call('DELETE',f"/api/planning/generated-drafts/{draft['id']}",token=token,expected=409)
call('POST','/api/planning/publish',token=token,expected=409)
print('Selected publication, removal, conflict-aware restoration and preservation of other lessons passed')
