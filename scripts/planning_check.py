"""Real PostgreSQL integration checks for manual planning and immutable publication."""
import concurrent.futures
import http.client
import json
import os
import subprocess
import time
import urllib.error
import urllib.request
BASE = 'http://localhost:8080'
def request(method, path, data=None, token=None, expected=200, base=BASE, headers=None):
    fields = {'Content-Type': 'application/json', **(headers or {})}
    if token: fields['Authorization'] = 'Bearer ' + token
    req = urllib.request.Request(base + path, data=None if data is None else json.dumps(data).encode(), headers=fields, method=method)
    try:
        with urllib.request.urlopen(req, timeout=20) as response: status, body = response.status, response.read()
    except urllib.error.HTTPError as error: status, body = error.code, error.read()
    if expected is not None: assert status == expected, (method, path, status, expected, body.decode())
    try:
        value = json.loads(body) if body else None
    except json.JSONDecodeError:
        if status < 400: raise
        value = body.decode()
    return (status, value) if expected is None else value

def login(name): return request('POST', '/api/auth/login', {'login': name, 'password': os.environ[name.upper() + '_PASSWORD']})['token']
def compose(*args): subprocess.run(['docker', 'compose', *args], check=True, stdout=subprocess.DEVNULL)
def wait(path, token=None):
    for _ in range(60):
        try:
            code, _ = request('GET', path, token=token, expected=None)
            if code == 200: return
        except (urllib.error.URLError, OSError, http.client.HTTPException): pass
        time.sleep(1)
    raise AssertionError('Not ready: ' + path)
dispatcher, student = login('dispatcher'), login('student')
request('GET', '/api/planning/lessons', expected=401)
for method, path, body in [('POST','/lessons',{}), ('PUT','/lessons/1',{}), ('DELETE','/lessons/1',None), ('POST','/publish',None), ('POST','/publications/1/retry',None)]:
    request(method, '/api/planning'+path, body, student, 403)
request('GET','/api/planning/lessons',token=student,expected=403)
assert request('GET','/api/planning/lessons',token=dispatcher) == []
calendar={'name':'Учебный период','from':'2026-09-01','to':'2026-12-31','slots':[{'weekday':1,'startsAt':'09:00','endsAt':'10:30'}],'excludedDates':['2026-11-02']}
request('POST','/api/planning/calendars',{'version':0,'input':calendar},student,403)
request('POST','/api/planning/calendars',{'version':0,'input':{**calendar,'excludedDates':['2027-01-01']}},dispatcher,400)
request('POST','/api/planning/calendars',{'version':0,'input':{**calendar,'slots':calendar['slots']+calendar['slots']}},dispatcher,400)
created_calendar=request('POST','/api/planning/calendars',{'version':0,'input':calendar},dispatcher)
edited_calendar=request('PUT',f"/api/planning/calendars/{created_calendar['id']}",{'version':1,'input':{**calendar,'name':'Обновлённый период'}},dispatcher)
assert edited_calendar['version']==2
request('DELETE',f"/api/planning/calendars/{created_calendar['id']}?version=1",token=dispatcher,expected=409)
created=[]
def entry(kind, name, **fields):
    value=request('POST','/api/catalog/'+kind,{'name':name,**fields},dispatcher,201)
    created.append((kind,value['id']));return value['id']
subject=entry('subjects','Проверка планирования',code='PLANNING-CI')
equipment=entry('equipment','Оборудование планирования')
groups=[entry('groups',f'Планирование-{i}',studentCount=25) for i in range(2)]
teachers=[entry('teachers',f'Преподаватель планирования-{i}',subjectIds=[subject]) for i in range(2)]
rooms=[entry('rooms',f'Аудитория планирования-{i}',capacity=30,roomType='Лекционная',equipmentIds=[equipment]) for i in range(2)]
work={'kind':'Практика','subjectId':subject,'participants':[{'groupId':groups[0],'subgroup':1},{'groupId':groups[1],'subgroup':0}],
      'teacherIds':[teachers[0]],'from':'2026-09-01','to':'2026-12-31','lessonCount':12,'durationMinutes':90,'equipmentIds':[equipment]}
request('POST','/api/planning/workload',{'version':0,'input':work},student,403)
request('POST','/api/planning/workload',{'version':0,'input':{**work,'lessonCount':0}},dispatcher,400)
request('POST','/api/planning/workload',{'version':0,'input':{**work,'subjectId':999999}},dispatcher,409)
# Неизвестная вместимость допустима только в несохраняемом предварительном результате.
unknown_group=entry('groups','Численность неизвестна',studentCount=None)
preview_equipment=entry('equipment','Оборудование непроверенного просмотра')
small_room=entry('rooms','Тесная аудитория просмотра',capacity=10,roomType='Лекционная',equipmentIds=[preview_equipment])
unknown_room=entry('rooms','Вместимость неизвестна',capacity=None,roomType='Лекционная',equipmentIds=[preview_equipment])
unknown_work=request('POST','/api/planning/workload',{'version':0,'input':{**work,'participants':[{'groupId':groups[0],'subgroup':0},{'groupId':unknown_group,'subgroup':0}],'teacherIds':[teachers[0]],'from':'2026-10-05','to':'2026-10-05','lessonCount':1,'equipmentIds':[preview_equipment]}},dispatcher)
unknown_request={'calendarId':created_calendar['id'],'workloadIds':[unknown_work['id']]}
strict_unknown=request('POST','/api/planning/workload-calculation/preview',unknown_request,dispatcher)
assert not strict_unknown['placed'] and strict_unknown['unplaced'],strict_unknown
preview_unknown=request('POST','/api/planning/workload-calculation/preview',{**unknown_request,'allowUnverifiedCapacity':True},dispatcher)
assert len(preview_unknown['placed'])==1 and preview_unknown['placed'][0]['capacityUnchecked'] and preview_unknown['placed'][0]['roomId']==unknown_room,preview_unknown
assert any('непроверенную вместимость' in warning for warning in preview_unknown['warnings']),preview_unknown
request('POST',f"/api/planning/workload-calculation/{preview_unknown['calculationId']}/apply",token=dispatcher,expected=409)
request('PUT',f'/api/catalog/groups/{unknown_group}',{'name':'Численность неизвестна','studentCount':20},dispatcher)
request('PUT',f'/api/catalog/rooms/{unknown_room}',{'name':'Вместимость неизвестна','capacity':50,'roomType':'Лекционная','equipmentIds':[preview_equipment]},dispatcher)
request('POST',f"/api/planning/workload-calculation/{preview_unknown['calculationId']}/apply",token=dispatcher,expected=409)
checked_preview=request('POST','/api/planning/workload-calculation/preview',unknown_request,dispatcher)
assert len(checked_preview['placed'])==1 and not checked_preview['placed'][0]['capacityUnchecked'] and checked_preview['placed'][0]['roomId']==unknown_room,checked_preview
checked_draft=request('POST',f"/api/planning/workload-calculation/{checked_preview['calculationId']}/apply",token=dispatcher)
request('DELETE',f"/api/planning/generated-drafts/{checked_draft['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/workload/{unknown_work['id']}?version=1",token=dispatcher,expected=204)
for kind,ident in [('rooms',unknown_room),('rooms',small_room),('equipment',preview_equipment),('groups',unknown_group)]:
    request('DELETE',f'/api/catalog/{kind}/{ident}',token=dispatcher,expected=204)
    created.remove((kind,ident))
origin={'sourceUrl':'https://edu.donstu.ru/Plans/Plan.aspx?id=1','sourceSha256':'a'*64,'sourceRowId':'row-1',
        'sourceValuesJson':'{"discipline":"Тест"}','sourceCellsJson':'[{"text":"Тест"}]',
        'hourField':'practice_hours','sourceHours':'24','suggestedPairs':12,'sourceGroupName':'ИС-21','sourceGroupId':'72674','sourceAcademicYear':'2026-2027','sourceKind':None}
request('POST','/api/planning/workload',{'version':0,'input':{**work,'origin':{**origin,'sourceSha256':'wrong'}}},dispatcher,400)
request('POST','/api/planning/workload',{'version':0,'input':{**work,'origin':{**origin,'sourceGroupName':'x'*201}}},dispatcher,400)
origin_work=request('POST','/api/planning/workload',{'version':0,'input':{**work,'origin':origin}},dispatcher)
assert origin_work['input']['origin']==origin
assert next(x for x in request('GET','/api/planning/workload',token=dispatcher) if x['id']==origin_work['id'])['input']['origin']==origin
request('DELETE',f"/api/planning/workload/{origin_work['id']}?version=1",token=dispatcher,expected=204)
estimate_origin={**origin,'sourceKind':'observed_schedule','hourField':'observed_pairs','sourceCellsJson':'[{"source_index":0,"source":{"замена":true}}]'}
request('POST','/api/planning/workload',{'version':0,'input':{**work,'origin':{**estimate_origin,'hourField':'practice_hours'}}},dispatcher,400)
estimate_work=request('POST','/api/planning/workload',{'version':0,'input':{**work,'origin':estimate_origin}},dispatcher)
assert next(x for x in request('GET','/api/planning/workload',token=dispatcher) if x['id']==estimate_work['id'])['input']['origin']==estimate_origin
request('DELETE',f"/api/planning/workload/{estimate_work['id']}?version=1",token=dispatcher,expected=204)
legacy_origin={key:value for key,value in origin.items() if key not in ('sourceGroupName','sourceGroupId','sourceAcademicYear','sourceKind')}
legacy_work=request('POST','/api/planning/workload',{'version':0,'input':{**work,'origin':legacy_origin}},dispatcher)
assert legacy_work['input']['origin']['sourceGroupName'] is None
request('DELETE',f"/api/planning/workload/{legacy_work['id']}?version=1",token=dispatcher,expected=204)
created_work=request('POST','/api/planning/workload',{'version':0,'input':work},dispatcher)
assert created_work['version']==1 and created_work['input']['participants']==work['participants']
request('GET','/api/planning/workload',token=student,expected=403)
assert any(x['id']==created_work['id'] for x in request('GET','/api/planning/workload',token=dispatcher))
edited_work=request('PUT',f"/api/planning/workload/{created_work['id']}",{'version':1,'input':{**work,'lessonCount':13}},dispatcher)
assert edited_work['version']==2 and edited_work['input']['lessonCount']==13
request('PUT',f"/api/planning/workload/{created_work['id']}",{'version':1,'input':work},dispatcher,409)
request('DELETE',f"/api/planning/workload/{created_work['id']}?version=1",token=dispatcher,expected=409)
assert request('GET','/api/planning/lessons',token=dispatcher)==[]
flexible_input={**work,'participants':[{'groupId':groups[0],'subgroup':0}],'from':'2026-10-05','to':'2026-10-12','lessonCount':1}
flexible=request('POST','/api/planning/workload',{'version':0,'input':flexible_input},dispatcher)
constrained=request('POST','/api/planning/workload',{'version':0,'input':{**flexible_input,'to':'2026-10-05'}},dispatcher)
priority=request('POST','/api/planning/workload-calculation/preview',{'calendarId':created_calendar['id'],'workloadIds':[flexible['id'],constrained['id']]},dispatcher)
assert not priority['unplaced'] and {x['workloadId']:x['date'] for x in priority['placed']}=={constrained['id']:'2026-10-05',flexible['id']:'2026-10-12'},priority
too_long=request('POST','/api/planning/workload',{'version':0,'input':{**flexible_input,'durationMinutes':120}},dispatcher)
no_slot=request('POST','/api/planning/workload-calculation/preview',{'calendarId':created_calendar['id'],'workloadIds':[too_long['id']]},dispatcher)
assert not no_slot['placed'] and len(no_slot['unplaced']) == 1, no_slot
unplaced = no_slot['unplaced'][0]
assert unplaced['workloadId'] == too_long['id'] and unplaced['count'] == 1, no_slot
assert no_slot['searchReport']['diagnostics']['outcome'] == 'no_candidates', no_slot
assert 'интервал от 120 мин' in unplaced['reason'] and 'доступный интервал: 90 мин' in unplaced['reason'], no_slot
for row in (flexible,constrained,too_long): request('DELETE',f"/api/planning/workload/{row['id']}?version=1",token=dispatcher,expected=204)
# Раннее начало — только третий приоритет: без перестановки вторая пара уходит на 16:00.
early_calendar=request('POST','/api/planning/calendars',{'version':0,'input':{'name':'Ранние пары','from':'2028-03-06','to':'2028-03-06','slots':[{'weekday':1,'startsAt':'09:00','endsAt':'10:30'},{'weekday':1,'startsAt':'10:45','endsAt':'12:15'},{'weekday':1,'startsAt':'16:00','endsAt':'17:30'}],'excludedDates':[]}},dispatcher)
early_blocks=[request('POST','/api/planning/unavailability',{'version':0,'input':{'kind':'teachers','resourceId':teacher,'date':'2028-03-06','startsAt':start,'endsAt':end,'reason':'Тест'}},dispatcher) for teacher,start,end in [(teachers[0],'16:00','17:30'),(teachers[1],'10:45','12:15')]]
early_input={**flexible_input,'from':'2028-03-06','to':'2028-03-06','lessonCount':1}
early_work=[request('POST','/api/planning/workload',{'version':0,'input':{**early_input,'teacherIds':[teacher]}},dispatcher) for teacher in teachers]
early_ids=[x['id'] for x in early_work]
early_result=request('POST','/api/planning/workload-calculation/preview',{'calendarId':early_calendar['id'],'workloadIds':early_ids,'preferEarlier':True,'spreadGroupDays':True},dispatcher)
assert not early_result['unplaced'] and early_result['preferEarlier'] and early_result['searchMethod']=='cp-sat',early_result
assert early_result['searchReport']['initialStartMinutes']==1500 and early_result['searchReport']['resultStartMinutes']==1185,early_result
assert {x['startsAt'][:5] for x in early_result['placed']}=={'09:00','10:45'},early_result
for row in early_work: request('DELETE',f"/api/planning/workload/{row['id']}?version=1",token=dispatcher,expected=204)
for row in early_blocks: request('DELETE',f"/api/planning/unavailability/{row['id']}?version=1",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/calendars/{early_calendar['id']}?version=1",token=dispatcher,expected=204)
# Пожелание распределить пары по дням учитывается только после числа размещённых занятий.
spread_calendar=request('POST','/api/planning/calendars',{'version':0,'input':{'name':'Распределение по дням','from':'2028-03-06','to':'2028-03-07','slots':[{'weekday':1,'startsAt':'09:00','endsAt':'10:30'},{'weekday':1,'startsAt':'10:45','endsAt':'12:15'},{'weekday':2,'startsAt':'09:00','endsAt':'10:30'}],'excludedDates':[]}},dispatcher)
spread_input={**flexible_input,'from':'2028-03-06','to':'2028-03-07','lessonCount':2}
spread_work=request('POST','/api/planning/workload',{'version':0,'input':spread_input},dispatcher)
base=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[spread_work['id']]},dispatcher)
assert len(base['placed'])==2 and len({x['date'] for x in base['placed']})==1,base
spread=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[spread_work['id']],'spreadAcrossDays':True},dispatcher)
assert spread['searchMethod']=='cp-sat' and len(spread['placed'])==2 and len({x['date'] for x in spread['placed']})==2,spread
assert {k:v for k,v in spread['searchReport'].items() if k!='diagnostics'}=={'attempted':True,'limitReached':False,'initialPlaced':2,'resultPlaced':2,'initialNewDays':1,'resultNewDays':2,'initialGroupDays':None,'resultGroupDays':None,'initialGaps':None,'resultGaps':None,'initialStartMinutes':None,'resultStartMinutes':None},spread['searchReport']
assert spread['searchReport']['diagnostics']['outcome']=='optimal' and spread['searchReport']['diagnostics']['candidatesChecked'] >= spread['searchReport']['diagnostics']['candidatesAccepted'] >= 2,spread['searchReport']
# Разные нагрузки одной группы: без предпочтения два занятия попадают на один день.
second_group_work=request('POST','/api/planning/workload',{'version':0,'input':{**spread_input,'lessonCount':1}},dispatcher)
first_group_work=request('POST','/api/planning/workload',{'version':0,'input':{**spread_input,'lessonCount':1}},dispatcher)
group_base=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[first_group_work['id'],second_group_work['id']]},dispatcher)
assert len(group_base['placed'])==2 and len({x['date'] for x in group_base['placed']})==1,group_base
group_spread=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[first_group_work['id'],second_group_work['id']],'spreadGroupDays':True},dispatcher)
assert group_spread['searchMethod']=='cp-sat' and len(group_spread['placed'])==2 and len({x['date'] for x in group_spread['placed']})==2,group_spread
assert group_spread['searchReport']['initialGroupDays']==1 and group_spread['searchReport']['resultGroupDays']==2,group_spread
# Сохранённая пара другой нагрузки занимает день группы для оценки удобства.
group_first=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[first_group_work['id']]},dispatcher)
assert group_first['placed'][0]['date']=='2028-03-06',group_first
group_first_draft=request('POST',f"/api/planning/workload-calculation/{group_first['calculationId']}/apply",token=dispatcher)
group_next_base=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[second_group_work['id']]},dispatcher)
assert len(group_next_base['placed'])==1 and group_next_base['placed'][0]['date']=='2028-03-06',group_next_base
group_next=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[second_group_work['id']],'spreadGroupDays':True},dispatcher)
assert group_next['searchMethod']=='cp-sat' and len(group_next['placed'])==1 and group_next['placed'][0]['date']=='2028-03-07',group_next
assert group_next['searchReport']['initialGroupDays']==0 and group_next['searchReport']['resultGroupDays']==1,group_next
second_group_draft=request('POST',f"/api/planning/workload-calculation/{group_next['calculationId']}/apply",token=dispatcher)
request('DELETE',f"/api/planning/generated-drafts/{second_group_draft['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/generated-drafts/{group_first_draft['id']}",token=dispatcher,expected=204)
# Та же оценка учитывает занятие, созданное вручную для группы.
group_manual=request('POST','/api/planning/lessons',{'groupId':groups[0],'teacherId':teachers[0],'subjectId':subject,'roomId':rooms[0],'date':'2028-03-06','startsAt':'09:00','endsAt':'10:30','equipmentIds':[equipment]},dispatcher)
group_after_manual=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[second_group_work['id']],'spreadGroupDays':True},dispatcher)
assert len(group_after_manual['placed'])==1 and group_after_manual['placed'][0]['date']=='2028-03-07',group_after_manual
request('DELETE',f"/api/planning/lessons/{group_manual['id']}",token=dispatcher,expected=204)
for row in (first_group_work,second_group_work): request('DELETE',f"/api/planning/workload/{row['id']}?version=1",token=dispatcher,expected=204)
updated_spread=request('PUT',f"/api/planning/workload/{spread_work['id']}",{'version':1,'input':{**spread_input,'lessonCount':3}},dispatcher)
three=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[spread_work['id']],'spreadAcrossDays':True},dispatcher)
assert len(three['placed'])==3 and not three['unplaced'],three
spread_draft=request('POST',f"/api/planning/workload-calculation/{three['calculationId']}/apply",token=dispatcher)
request('DELETE',f"/api/planning/generated-drafts/{spread_draft['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/workload/{spread_work['id']}?version={updated_spread['version']}",token=dispatcher,expected=204)
# Повторный расчёт учитывает дни ранее сохранённых пар той же нагрузки.
existing_work=request('POST','/api/planning/workload',{'version':0,'input':{**spread_input,'lessonCount':1}},dispatcher)
existing_first=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[existing_work['id']]},dispatcher)
assert existing_first['placed'][0]['date']=='2028-03-06',existing_first
existing_draft=request('POST',f"/api/planning/workload-calculation/{existing_first['calculationId']}/apply",token=dispatcher)
existing_update=request('PUT',f"/api/planning/workload/{existing_work['id']}",{'version':1,'input':{**spread_input,'lessonCount':2}},dispatcher)
existing_base=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[existing_work['id']]},dispatcher)
assert len(existing_base['placed'])==1 and existing_base['placed'][0]['date']=='2028-03-06',existing_base
existing_spread=request('POST','/api/planning/workload-calculation/preview',{'calendarId':spread_calendar['id'],'workloadIds':[existing_work['id']],'spreadAcrossDays':True},dispatcher)
assert existing_spread['searchMethod']=='cp-sat' and len(existing_spread['placed'])==1 and existing_spread['placed'][0]['date']=='2028-03-07',existing_spread
assert existing_spread['searchReport']['initialNewDays']==0 and existing_spread['searchReport']['resultNewDays']==1,existing_spread['searchReport']
existing_second=request('POST',f"/api/planning/workload-calculation/{existing_spread['calculationId']}/apply",token=dispatcher)
request('DELETE',f"/api/planning/generated-drafts/{existing_second['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/generated-drafts/{existing_draft['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/workload/{existing_work['id']}?version={existing_update['version']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/calendars/{spread_calendar['id']}?version=1",token=dispatcher,expected=204)
# Окно — свободный интервал между существующим и новым занятием, не обычный перерыв.
gap_calendar=request('POST','/api/planning/calendars',{'version':0,'input':{'name':'Проверка окон','from':'2028-03-06','to':'2028-03-06','slots':[{'weekday':1,'startsAt':'09:00','endsAt':'10:30'},{'weekday':1,'startsAt':'10:45','endsAt':'12:15'},{'weekday':1,'startsAt':'13:00','endsAt':'14:30'}],'excludedDates':[]}},dispatcher)
gap_manual=request('POST','/api/planning/lessons',{'groupId':groups[0],'teacherId':teachers[0],'subjectId':subject,'roomId':rooms[0],'date':'2028-03-06','startsAt':'13:00','endsAt':'14:30','equipmentIds':[equipment]},dispatcher)
gap_work=request('POST','/api/planning/workload',{'version':0,'input':{**flexible_input,'from':'2028-03-06','to':'2028-03-06','lessonCount':1}},dispatcher)
gap_result=request('POST','/api/planning/workload-calculation/preview',{'calendarId':gap_calendar['id'],'workloadIds':[gap_work['id']],'minimizeGroupGaps':True},dispatcher)
assert gap_result['searchMethod']=='cp-sat' and gap_result['placed'][0]['startsAt'].startswith('10:45'),gap_result
assert gap_result['searchReport']['initialGaps']==1 and gap_result['searchReport']['resultGaps']==0,gap_result
request('DELETE',f"/api/planning/lessons/{gap_manual['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/workload/{gap_work['id']}?version=1",token=dispatcher,expected=204)
# Занятие второй подгруппы не закрывает окно у первой.
sg_late_calendar=request('POST','/api/planning/calendars',{'version':0,'input':{'name':'Первая подгруппа поздно','from':'2028-03-06','to':'2028-03-06','slots':[{'weekday':1,'startsAt':'13:00','endsAt':'14:30'}],'excludedDates':[]}},dispatcher)
sg_middle_calendar=request('POST','/api/planning/calendars',{'version':0,'input':{'name':'Вторая подгруппа в середине','from':'2028-03-06','to':'2028-03-06','slots':[{'weekday':1,'startsAt':'10:45','endsAt':'12:15'}],'excludedDates':[]}},dispatcher)
sg_input={**flexible_input,'from':'2028-03-06','to':'2028-03-06','lessonCount':1,'participants':[{'groupId':groups[0],'subgroup':1}]}
sg_first=request('POST','/api/planning/workload',{'version':0,'input':sg_input},dispatcher)
sg_second=request('POST','/api/planning/workload',{'version':0,'input':{**sg_input,'participants':[{'groupId':groups[0],'subgroup':2}],'teacherIds':[teachers[1]]}},dispatcher)
sg_first_calc=request('POST','/api/planning/workload-calculation/preview',{'calendarId':sg_late_calendar['id'],'workloadIds':[sg_first['id']]},dispatcher)
sg_first_draft=request('POST',f"/api/planning/workload-calculation/{sg_first_calc['calculationId']}/apply",token=dispatcher)
sg_second_calc=request('POST','/api/planning/workload-calculation/preview',{'calendarId':sg_middle_calendar['id'],'workloadIds':[sg_second['id']]},dispatcher)
sg_second_draft=request('POST',f"/api/planning/workload-calculation/{sg_second_calc['calculationId']}/apply",token=dispatcher)
sg_new=request('POST','/api/planning/workload',{'version':0,'input':sg_input},dispatcher)
sg_result=request('POST','/api/planning/workload-calculation/preview',{'calendarId':gap_calendar['id'],'workloadIds':[sg_new['id']],'minimizeGroupGaps':True},dispatcher)
assert sg_result['searchMethod']=='cp-sat' and sg_result['placed'][0]['startsAt'].startswith('10:45'),sg_result
assert sg_result['searchReport']['initialGaps']==1 and sg_result['searchReport']['resultGaps']==0,sg_result
sg_new_draft=request('POST',f"/api/planning/workload-calculation/{sg_result['calculationId']}/apply",token=dispatcher)
for draft in (sg_new_draft,sg_second_draft,sg_first_draft): request('DELETE',f"/api/planning/generated-drafts/{draft['id']}",token=dispatcher,expected=204)
for row in (sg_first,sg_second,sg_new): request('DELETE',f"/api/planning/workload/{row['id']}?version=1",token=dispatcher,expected=204)
for item in (sg_late_calendar,sg_middle_calendar): request('DELETE',f"/api/planning/calendars/{item['id']}?version=1",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/calendars/{gap_calendar['id']}?version=1",token=dispatcher,expected=204)
weekly_calendar=request('POST','/api/planning/calendars',{'version':0,'input':{'name':'Недельный предел','from':'2026-10-05','to':'2026-10-13','slots':[{'weekday':1,'startsAt':'09:00','endsAt':'10:30'},{'weekday':2,'startsAt':'09:00','endsAt':'10:30'}],'excludedDates':[]}},dispatcher)
weekly_input={**flexible_input,'to':'2026-10-13','lessonCount':2,'maxPerWeek':1}
request('POST','/api/planning/workload',{'version':0,'input':{**weekly_input,'maxPerWeek':0}},dispatcher,400)
weekly_work=request('POST','/api/planning/workload',{'version':0,'input':weekly_input},dispatcher)
weekly_plan=request('POST','/api/planning/workload-calculation/preview',{'calendarId':weekly_calendar['id'],'workloadIds':[weekly_work['id']]},dispatcher)
assert [x['date'] for x in weekly_plan['placed']]==['2026-10-05','2026-10-12'] and not weekly_plan['unplaced'],weekly_plan
weekly_draft=request('POST',f"/api/planning/workload-calculation/{weekly_plan['calculationId']}/apply",token=dispatcher)
weekly_path=f"/api/planning/generated-drafts/{weekly_draft['id']}/lessons/{weekly_work['id']}"
weekly_edit={'version':1,'date':'2026-10-13','startsAt':'09:00','endsAt':'10:30','teacherId':teachers[0],'roomId':rooms[0]}
request('PUT',weekly_path+'/1',weekly_edit,dispatcher,409)
request('DELETE',weekly_path+'/2?version=1',token=dispatcher)
request('PUT',weekly_path+'/1',{**weekly_edit,'version':2},dispatcher)
request('PUT',weekly_path+'/2/restore',{'version':3},dispatcher,409)
request('DELETE',f"/api/planning/generated-drafts/{weekly_draft['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/workload/{weekly_work['id']}?version=1",token=dispatcher,expected=204)
# Явные объёмы двух недель, неполный календарь и исправление рассчитанной пары.
targets = [{'weekStart': '2026-10-05', 'lessonCount': 1}, {'weekStart': '2026-10-12', 'lessonCount': 2}]
target_input = {**weekly_input, 'lessonCount': 3, 'maxPerWeek': None, 'weekTargets': targets}
for invalid in ({**target_input, 'maxPerWeek': 1}, {**target_input, 'lessonCount': 4},
                {**target_input, 'weekTargets': [targets[0], {**targets[1], 'weekStart': '2026-10-13'}]},
                {**target_input, 'weekTargets': [targets[0], {**targets[1], 'weekStart': '2026-10-05'}]}):
    request('POST', '/api/planning/workload', {'version': 0, 'input': invalid}, dispatcher, 400)
target_work = request('POST', '/api/planning/workload', {'version': 0, 'input': target_input}, dispatcher)
assert target_work['input']['weekTargets'] == targets
short_calendar = request('POST', '/api/planning/calendars', {'version': 0, 'input': {
    **weekly_calendar['input'], 'name': 'Нет слотов второй недели', 'excludedDates': ['2026-10-12', '2026-10-13']}}, dispatcher)
target_request = {'calendarId': short_calendar['id'], 'workloadIds': [target_work['id']]}
partial = request('POST', '/api/planning/workload-calculation/preview', target_request, dispatcher)
assert [p['date'] for p in partial['placed']] == ['2026-10-05'], partial
assert partial['unplaced'][0]['weeks'] == [
    {'weekStart': '2026-10-12', 'count': 2, 'reason': 'В этой неделе нет подходящих интервалов в календаре.'}], partial
assert partial['weekCoverage'] == [{
    'workloadId': target_work['id'], 'subjectId': target_input['subjectId'], 'kind': target_input['kind'],
    'participants': target_input['participants'], 'weeks': [
        {'weekStart': '2026-10-05', 'label': None, 'planned': 1, 'assigned': 0, 'placed': 1, 'reason': None},
        {'weekStart': '2026-10-12', 'label': None, 'planned': 2, 'assigned': 0, 'placed': 0,
         'reason': 'В этой неделе нет подходящих интервалов в календаре.',
         'diagnosis': {'checked': 0, 'limitReached': False,
                       'setupIssue': 'В этой неделе нет подходящих интервалов в календаре.', 'rejections': [], 'suggestions': []}}
    ]
}], partial
request('POST', f"/api/planning/workload-calculation/{partial['calculationId']}/apply", token=dispatcher, expected=409)
target_request['calendarId'] = weekly_calendar['id']
complete = request('POST', '/api/planning/workload-calculation/preview', target_request, dispatcher)
assert not complete['unplaced'] and [p['date'] for p in complete['placed']] == ['2026-10-05', '2026-10-12', '2026-10-13'], complete
target_draft = request('POST', f"/api/planning/workload-calculation/{complete['calculationId']}/apply", token=dispatcher)
repeat = request('POST', '/api/planning/workload-calculation/preview', target_request, dispatcher)
assert not repeat['placed'] and not repeat['unplaced'], repeat
assert [(week['planned'], week['assigned'], week['placed']) for week in repeat['weekCoverage'][0]['weeks']] == [
    (1, 1, 0), (2, 2, 0)], repeat
target_root = f"/api/planning/generated-drafts/{target_draft['id']}"
first_target = f"{target_root}/lessons/{target_work['id']}/1"
request('PUT', first_target, weekly_edit, dispatcher, 409)
request('PUT', first_target, {**weekly_edit, 'date': '2026-10-06'}, dispatcher)
request('DELETE', first_target + '?version=2', token=dispatcher)
request('PUT', first_target + '/restore', {'version': 3}, dispatcher)
revision = request('POST', target_root + '/publication-preview', token=dispatcher)
request('PUT', f"/api/planning/workload/{target_work['id']}", {'version': 1, 'input': {
    **target_input, 'weekTargets': [{**targets[0], 'lessonCount': 2}, {**targets[1], 'lessonCount': 1}]}}, dispatcher)
request('POST', f"{target_root}/publication-plans/{revision['id']}/confirm", token=dispatcher, expected=409)
request('DELETE', target_root, token=dispatcher, expected=204)
request('DELETE', f"/api/planning/workload/{target_work['id']}?version=2", token=dispatcher, expected=204)
request('DELETE', f"/api/planning/calendars/{short_calendar['id']}?version=1", token=dispatcher, expected=204)
unlimited=request('POST','/api/planning/workload',{'version':0,'input':{**weekly_input,'maxPerWeek':None}},dispatcher)
unlimited_plan=request('POST','/api/planning/workload-calculation/preview',{'calendarId':weekly_calendar['id'],'workloadIds':[unlimited['id']]},dispatcher)
assert [x['date'] for x in unlimited_plan['placed']]==['2026-10-05','2026-10-06'],unlimited_plan
unlimited_draft=request('POST',f"/api/planning/workload-calculation/{unlimited_plan['calculationId']}/apply",token=dispatcher)
request('PUT',f"/api/planning/workload/{unlimited['id']}",{'version':1,'input':{**weekly_input,'maxPerWeek':1}},dispatcher)
weekly_publish=request('POST',f"/api/planning/generated-drafts/{unlimited_draft['id']}/publication-preview",token=dispatcher)
request('POST',f"/api/planning/generated-drafts/{unlimited_draft['id']}/publication-plans/{weekly_publish['id']}/confirm",token=dispatcher,expected=409)
request('DELETE',f"/api/planning/generated-drafts/{unlimited_draft['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/workload/{unlimited['id']}?version=2",token=dispatcher,expected=204)
source_input={**weekly_input,'lessonCount':1,'maxPerWeek':None}
source_work=request('POST','/api/planning/workload',{'version':0,'input':source_input},dispatcher)
source_calc=request('POST','/api/planning/workload-calculation/preview',{'calendarId':weekly_calendar['id'],'workloadIds':[source_work['id']]},dispatcher)
source_draft=request('POST',f"/api/planning/workload-calculation/{source_calc['calculationId']}/apply",token=dispatcher)
request('PUT',f"/api/planning/workload/{source_work['id']}",{'version':1,'input':{**source_input,'kind':'Лекция'}},dispatcher)
source_plan=request('POST',f"/api/planning/generated-drafts/{source_draft['id']}/publication-preview",token=dispatcher)
request('POST',f"/api/planning/generated-drafts/{source_draft['id']}/publication-plans/{source_plan['id']}/confirm",token=dispatcher,expected=409)
request('PUT',f"/api/planning/workload/{source_work['id']}",{'version':2,'input':source_input},dispatcher)
request('PUT',f"/api/planning/calendars/{weekly_calendar['id']}",{'version':1,'input':{**weekly_calendar['input'],'excludedDates':['2026-10-05']}},dispatcher)
source_plan=request('POST',f"/api/planning/generated-drafts/{source_draft['id']}/publication-preview",token=dispatcher)
request('POST',f"/api/planning/generated-drafts/{source_draft['id']}/publication-plans/{source_plan['id']}/confirm",token=dispatcher,expected=409)
request('DELETE',f"/api/planning/generated-drafts/{source_draft['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/workload/{source_work['id']}?version=3",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/calendars/{weekly_calendar['id']}?version=2",token=dispatcher,expected=204)
marked_input={'name':'Явные недели','from':'2026-09-07','to':'2026-09-21','slots':[{'weekday':1,'startsAt':'09:00','endsAt':'10:30'}],'excludedDates':[],
              'weeks':[{'start':'2026-09-07','label':'Верхняя'},{'start':'2026-09-14','label':'Нижняя'}]}
request('POST','/api/planning/calendars',{'version':0,'input':{**marked_input,'weeks':[{'start':'2026-09-08','label':'Верхняя'}]}},dispatcher,400)
marked_calendar=request('POST','/api/planning/calendars',{'version':0,'input':marked_input},dispatcher)
marked_work_input={**flexible_input,'from':'2026-09-07','to':'2026-09-21','weekLabels':['верхняя']}
marked_work=request('POST','/api/planning/workload',{'version':0,'input':marked_work_input},dispatcher)
marked_plan=request('POST','/api/planning/workload-calculation/preview',{'calendarId':marked_calendar['id'],'workloadIds':[marked_work['id']]},dispatcher)
assert len(marked_plan['placed'])==1 and marked_plan['placed'][0]['date']=='2026-09-07' and marked_plan['placed'][0]['weekLabel']=='Верхняя',marked_plan
unmarked_work=request('POST','/api/planning/workload',{'version':0,'input':{**marked_work_input,'weekLabels':['Неизвестная']}},dispatcher)
unmarked_plan=request('POST','/api/planning/workload-calculation/preview',{'calendarId':marked_calendar['id'],'workloadIds':[unmarked_work['id']]},dispatcher)
assert not unmarked_plan['placed'] and unmarked_plan['unplaced'][0]['count']==1,unmarked_plan
marked_draft=request('POST',f"/api/planning/workload-calculation/{marked_plan['calculationId']}/apply",token=dispatcher)
marked_preview=request('POST',f"/api/planning/generated-drafts/{marked_draft['id']}/publication-preview",token=dispatcher)
assert marked_preview['lessons'][0]['weekType']=='Верхняя',marked_preview
request('PUT',f"/api/planning/calendars/{marked_calendar['id']}",{'version':1,'input':{**marked_input,'weeks':[{'start':'2026-09-07','label':'Нижняя'}]}},dispatcher)
request('POST',f"/api/planning/generated-drafts/{marked_draft['id']}/publication-plans/{marked_preview['id']}/confirm",token=dispatcher,expected=409)
request('DELETE',f"/api/planning/generated-drafts/{marked_draft['id']}",token=dispatcher,expected=204)
for row in (marked_work,unmarked_work): request('DELETE',f"/api/planning/workload/{row['id']}?version=1",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/calendars/{marked_calendar['id']}?version=2",token=dispatcher,expected=204)
retry_block=request('POST','/api/planning/unavailability',{'version':0,'input':{'kind':'teachers','resourceId':teachers[0],'date':'2026-10-12','startsAt':'09:00','endsAt':'10:30','reason':'Заседание'}},dispatcher)
retry_flexible=request('POST','/api/planning/workload',{'version':0,'input':{**flexible_input,'teacherIds':[teachers[1]]}},dispatcher)
retry_constrained=request('POST','/api/planning/workload',{'version':0,'input':{**flexible_input,'teacherIds':[teachers[0]]}},dispatcher)
retry_result=request('POST','/api/planning/workload-calculation/preview',{'calendarId':created_calendar['id'],'workloadIds':[retry_flexible['id'],retry_constrained['id']]},dispatcher)
assert not retry_result['unplaced'] and {x['workloadId']:x['date'] for x in retry_result['placed']}=={retry_constrained['id']:'2026-10-05',retry_flexible['id']:'2026-10-12'},retry_result
for row in (retry_flexible,retry_constrained): request('DELETE',f"/api/planning/workload/{row['id']}?version=1",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/unavailability/{retry_block['id']}?version=1",token=dispatcher,expected=204)
third_teacher=entry('teachers','Преподаватель ограниченного поиска',subjectIds=[subject])
search_calendar=request('POST','/api/planning/calendars',{'version':0,'input':{'name':'Поиск с возвратом','from':'2026-10-05','to':'2026-10-19','slots':[{'weekday':1,'startsAt':'09:00','endsAt':'10:30'}],'excludedDates':[]}},dispatcher)
search_blocks=[]
for teacher_id,date in [(teachers[0],'2026-10-19'),(teachers[1],'2026-10-12'),(teachers[1],'2026-10-19'),(third_teacher,'2026-10-12')]:
    search_blocks.append(request('POST','/api/planning/unavailability',{'version':0,'input':{'kind':'teachers','resourceId':teacher_id,'date':date,'startsAt':'09:00','endsAt':'10:30','reason':'Недоступен'}},dispatcher))
search_rows=[]
for teacher_id in (teachers[0],teachers[1],third_teacher):
    search_rows.append(request('POST','/api/planning/workload',{'version':0,'input':{**flexible_input,'to':'2026-10-19','teacherIds':[teacher_id]}},dispatcher))
searched=request('POST','/api/planning/workload-calculation/preview',{'calendarId':search_calendar['id'],'workloadIds':[row['id'] for row in search_rows]},dispatcher)
assert not searched['unplaced'] and {x['workloadId']:x['date'] for x in searched['placed']}=={search_rows[1]['id']:'2026-10-05',search_rows[0]['id']:'2026-10-12',search_rows[2]['id']:'2026-10-19'},searched
assert searched['searchMethod']=='cp-sat', searched
# Модель разрешает занятия разных подгрупп одновременно, но запрещает пару всей группы в то же время.
subgroup_group=entry('groups','CP-SAT подгруппы',studentCount=20)
subgroup_teachers=[entry('teachers',f'CP-SAT преподаватель подгруппы {i}',subjectIds=[subject]) for i in range(3)]
subgroup_room=entry('rooms','CP-SAT аудитория подгрупп',capacity=30,roomType='Лекционная',equipmentIds=[equipment])
subgroup_work=[]
for subgroup,teacher_id in [(1,subgroup_teachers[0]),(2,subgroup_teachers[1]),(0,subgroup_teachers[2])]:
    subgroup_work.append(request('POST','/api/planning/workload',{'version':0,'input':{**flexible_input,'participants':[{'groupId':subgroup_group,'subgroup':subgroup}],'teacherIds':[teacher_id],'to':'2026-10-05'}},dispatcher))
subgroup_result=request('POST','/api/planning/workload-calculation/preview',{'calendarId':search_calendar['id'],'workloadIds':[row['id'] for row in search_rows+subgroup_work]},dispatcher)
assert subgroup_result['searchMethod']=='cp-sat' and len(subgroup_result['placed'])==5 and sum(x['count'] for x in subgroup_result['unplaced'])==1,subgroup_result
subgroup_placed=[x for x in subgroup_result['placed'] if x['workloadId'] in [row['id'] for row in subgroup_work]]
assert {x['participants'][0]['subgroup'] for x in subgroup_placed}=={1,2},subgroup_placed
assert len({x['roomId'] for x in subgroup_placed})==2 and len({x['teacherId'] for x in subgroup_placed})==2,subgroup_placed
request('POST',f"/api/planning/workload-calculation/{subgroup_result['calculationId']}/apply",token=dispatcher,expected=409)
for row in subgroup_work: request('DELETE',f"/api/planning/workload/{row['id']}?version=1",token=dispatcher,expected=204)
for teacher_id in subgroup_teachers:
    request('DELETE',f'/api/catalog/teachers/{teacher_id}',token=dispatcher,expected=204)
    created.remove(('teachers',teacher_id))
request('DELETE',f'/api/catalog/rooms/{subgroup_room}',token=dispatcher,expected=204)
created.remove(('rooms',subgroup_room))
request('DELETE',f'/api/catalog/groups/{subgroup_group}',token=dispatcher,expected=204)
created.remove(('groups',subgroup_group))
# Больше прежних 12 занятий: трудная тройка и десять занятий на следующих неделях.
large_calendar=request('POST','/api/planning/calendars',{'version':0,'input':{'name':'CP-SAT больше 12','from':'2026-10-05','to':'2026-12-28','slots':[{'weekday':1,'startsAt':'09:00','endsAt':'10:30'}],'excludedDates':[]}},dispatcher)
large_extra=request('POST','/api/planning/workload',{'version':0,'input':{**flexible_input,'from':'2026-10-26','to':'2026-12-28','lessonCount':10,'maxPerWeek':1}},dispatcher)
large_result=request('POST','/api/planning/workload-calculation/preview',{'calendarId':large_calendar['id'],'workloadIds':[row['id'] for row in search_rows]+[large_extra['id']]},dispatcher)
assert large_result['searchMethod']=='cp-sat' and len(large_result['placed'])==13 and not large_result['unplaced'],large_result
# Невозможное занятие не должно мешать улучшить остальные, но частичное решение нельзя применить.
large_impossible=request('POST','/api/planning/workload',{'version':0,'input':{**flexible_input,'durationMinutes':120}},dispatcher)
partial=request('POST','/api/planning/workload-calculation/preview',{'calendarId':large_calendar['id'],'workloadIds':[row['id'] for row in search_rows]+[large_extra['id'],large_impossible['id']]},dispatcher)
assert partial['searchMethod']=='cp-sat' and len(partial['placed'])==13 and sum(x['count'] for x in partial['unplaced'])==1,partial
request('POST',f"/api/planning/workload-calculation/{partial['calculationId']}/apply",token=dispatcher,expected=409)
request('DELETE',f"/api/planning/workload/{large_impossible['id']}?version=1",token=dispatcher,expected=204)
large_draft=request('POST',f"/api/planning/workload-calculation/{large_result['calculationId']}/apply",token=dispatcher)
assert large_draft['lessons']==13
request('DELETE',f"/api/planning/generated-drafts/{large_draft['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/workload/{large_extra['id']}?version=1",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/calendars/{large_calendar['id']}?version=1",token=dispatcher,expected=204)
searched_draft=request('POST',f"/api/planning/workload-calculation/{searched['calculationId']}/apply",token=dispatcher)
assert searched_draft['lessons']==3
request('DELETE',f"/api/planning/generated-drafts/{searched_draft['id']}",token=dispatcher,expected=204)
impossible_block=request('POST','/api/planning/unavailability',{'version':0,'input':{'kind':'teachers','resourceId':third_teacher,'date':'2026-10-19','startsAt':'09:00','endsAt':'10:30','reason':'Недоступен'}},dispatcher)
impossible=request('POST','/api/planning/workload-calculation/preview',{'calendarId':search_calendar['id'],'workloadIds':[row['id'] for row in search_rows]},dispatcher)
assert len(impossible['placed'])==2 and sum(x['count'] for x in impossible['unplaced'])==1,impossible
request('POST',f"/api/planning/workload-calculation/{impossible['calculationId']}/apply",token=dispatcher,expected=409)
request('DELETE',f"/api/planning/unavailability/{impossible_block['id']}?version=1",token=dispatcher,expected=204)
for row in search_rows: request('DELETE',f"/api/planning/workload/{row['id']}?version=1",token=dispatcher,expected=204)
for row in search_blocks: request('DELETE',f"/api/planning/unavailability/{row['id']}?version=1",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/calendars/{search_calendar['id']}?version=1",token=dispatcher,expected=204)
request('DELETE',f'/api/catalog/teachers/{third_teacher}',token=dispatcher,expected=204)
created.remove(('teachers',third_teacher))
calculation_work=request('POST','/api/planning/workload',{'version':0,'input':{**work,'participants':[{'groupId':groups[0],'subgroup':1}],'from':'2026-10-05','to':'2026-10-12','lessonCount':2}},dispatcher)
calculation={'calendarId':created_calendar['id'],'workloadIds':[calculation_work['id']]}
request('POST','/api/planning/workload-calculation/preview',calculation,student,403)
preview=request('POST','/api/planning/workload-calculation/preview',calculation,dispatcher)
assert [x['date'] for x in preview['placed']]==['2026-10-05','2026-10-12'] and not preview['unplaced'],preview
full_result=preview['calculationId']
# Поток авторизован так же, как обычный расчёт; ошибки не выдаются за результат.
stream_path='/api/planning/workload-calculation/preview-stream'
request('POST',stream_path,calculation,student,403)
def stream_request(payload):
    return urllib.request.urlopen(urllib.request.Request(BASE+stream_path,json.dumps(payload).encode(),{'Content-Type':'application/json','Authorization':'Bearer '+dispatcher},method='POST'),timeout=30)
with stream_request({'calendarId':created_calendar['id'],'workloadIds':[]}) as response:
    events=[json.loads(line) for line in response]
assert events[-1]['type']=='error' and events[-1]['status']==400 and not any(e['type']=='result' for e in events),events
# Держим настоящую блокировку Planning: событие ожидания должно прийти до её освобождения.
locker=subprocess.Popen(['docker','compose','exec','-T','planning-db','psql','-U','studyflow','-d','planning','-c','SELECT pg_advisory_lock(402001); SELECT pg_sleep(8);'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
try:
    deadline=time.monotonic()+15
    while time.monotonic()<deadline:
        check=subprocess.run(['docker','compose','exec','-T','planning-db','psql','-U','studyflow','-d','planning','-Atc',"SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype='advisory' AND objid=402001 AND granted);"],capture_output=True,text=True,check=True)
        if check.stdout.strip()=='t': break
        time.sleep(.1)
    else: raise AssertionError('Не удалось занять блокировку для проверки потока')
    with stream_request(calculation) as response:
        first=json.loads(response.readline()); second=json.loads(response.readline())
        assert first['type']=='progress' and first['progress']['phase']=='catalog',first
        assert second['type']=='progress' and second['progress']['phase']=='waiting' and locker.poll() is None,second
        # Закрытие потока отменяет запрос; черновик и публикация при этом не меняются.
    locker.wait(timeout=15)
finally:
    if locker.poll() is None: locker.terminate(); locker.wait(timeout=10)
with stream_request(calculation) as response:
    events=[json.loads(line) for line in response]
phases=[e['progress']['phase'] for e in events if e['type']=='progress']
assert phases[:2]==['catalog','waiting'] and 'occupancy' in phases and 'sequential' in phases and phases[-1]=='saving',phases
assert events[-1]['type']=='result' and events[-1]['status']==200 and [x['date'] for x in events[-1]['data']['placed']]==['2026-10-05','2026-10-12'],events[-1]
placed_events=[e['progress'] for e in events if e['type']=='progress' and e['progress']['phase']=='sequential_placed']
assert [e['placed'] for e in placed_events]==[1,2] and all(e['pass']==1 for e in placed_events),placed_events
assert [e['lesson'] for e in placed_events]==events[-1]['data']['placed'],placed_events
assert request('GET','/api/planning/lessons',token=dispatcher)==[]
occupied=request('POST','/api/planning/lessons',{'groupId':groups[1],'teacherId':teachers[0],'subjectId':subject,'roomId':rooms[1],'date':'2026-10-05','startsAt':'09:00','endsAt':'10:30','equipmentIds':[equipment]},dispatcher)
request('POST',f'/api/planning/workload-calculation/{full_result}/apply',token=dispatcher,expected=409)
preview=request('POST','/api/planning/workload-calculation/preview',calculation,dispatcher)
assert len(preview['placed'])==1 and preview['placed'][0]['date']=='2026-10-12' and preview['unplaced'][0]['count']==1,preview
request('DELETE',f"/api/planning/lessons/{occupied['id']}",token=dispatcher,expected=204)
apply_group_block=request('POST','/api/planning/unavailability',{'version':0,'input':{'kind':'groups','resourceId':groups[0],'subgroup':1,'date':'2026-10-05','startsAt':'09:00','endsAt':'10:30','reason':'Подгруппа недоступна'}},dispatcher)
request('POST',f'/api/planning/workload-calculation/{full_result}/apply',token=dispatcher,expected=409)
request('DELETE',f"/api/planning/unavailability/{apply_group_block['id']}?version=1",token=dispatcher,expected=204)
calc_block=request('POST','/api/planning/unavailability',{'version':0,'input':{'kind':'teachers','resourceId':teachers[0],'date':'2026-10-05','startsAt':'09:00','endsAt':'10:30','reason':'Заседание'}},dispatcher)
preview=request('POST','/api/planning/workload-calculation/preview',calculation,dispatcher)
assert len(preview['placed'])==1 and preview['placed'][0]['date']=='2026-10-12' and preview['unplaced'][0]['count']==1,preview
request('POST',f"/api/planning/workload-calculation/{preview['calculationId']}/apply",token=dispatcher,expected=409)
assert request('GET','/api/planning/lessons',token=dispatcher)==[]
request('DELETE',f"/api/planning/unavailability/{calc_block['id']}?version=1",token=dispatcher,expected=204)
updated_calc_work=request('PUT',f"/api/planning/workload/{calculation_work['id']}",{'version':1,'input':{**calculation_work['input'],'kind':'Лабораторная'}},dispatcher)
request('POST',f'/api/planning/workload-calculation/{full_result}/apply',token=dispatcher,expected=409)
preview=request('POST','/api/planning/workload-calculation/preview',calculation,dispatcher)
parallel_preview=request('POST','/api/planning/workload-calculation/preview',calculation,dispatcher)
with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
    applied=list(pool.map(lambda _: request('POST',f"/api/planning/workload-calculation/{preview['calculationId']}/apply",token=dispatcher,expected=None),range(2)))
assert sorted(x[0] for x in applied)==[200,409],applied
draft=next(x[1] for x in applied if x[0]==200)
assert draft['lessons']==2
blocked_delete=request('DELETE',f"/api/planning/workload/{calculation_work['id']}?version={updated_calc_work['version']}",token=dispatcher,expected=409)
assert 'рассчитанном черновике' in blocked_delete['message']
blocked_calendar=request('DELETE',f"/api/planning/calendars/{created_calendar['id']}?version={edited_calendar['version']}",token=dispatcher,expected=409)
assert 'рассчитанном черновике' in blocked_calendar['message']
assert next(x for x in request('GET','/api/planning/workload',token=dispatcher) if x['id']==calculation_work['id'])['assignedCount']==2
overlap_result=request('POST',f"/api/planning/workload-calculation/{parallel_preview['calculationId']}/apply",token=dispatcher,expected=409)
assert 'нагрузки уже размещена' in overlap_result['message'],overlap_result
again=request('POST','/api/planning/workload-calculation/preview',calculation,dispatcher)
assert not again['placed'] and not again['unplaced'] and again['alreadyScheduled'][0]['count']==2,again
request('POST',f"/api/planning/workload-calculation/{preview['calculationId']}/apply",token=dispatcher,expected=409)
generated=next(x for x in request('GET','/api/planning/generated-drafts',token=dispatcher) if x['id']==draft['id'])
assert generated['lessons'][0]['kind']=='Лабораторная' and generated['lessons'][0]['participants']==[{'groupId':groups[0],'subgroup':1}]
edit_path=f"/api/planning/generated-drafts/{draft['id']}/lessons/{calculation_work['id']}/1"
edit={'version':generated['version'],'date':'2026-10-05','startsAt':'09:00','endsAt':'10:30','teacherId':teachers[0],'roomId':rooms[1]}
request('PUT',edit_path,{**edit,'date':'2026-10-19'},dispatcher,409)
request('PUT',edit_path,{**edit,'date':'2026-10-12'},dispatcher,409)
publication_before_edit=request('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-preview",token=dispatcher)
edit_group_block=request('POST','/api/planning/unavailability',{'version':0,'input':{'kind':'groups','resourceId':groups[0],'subgroup':1,'date':'2026-10-05','startsAt':'09:00','endsAt':'10:30','reason':'Подгруппа недоступна'}},dispatcher)
request('PUT',edit_path,edit,dispatcher,409)
request('DELETE',f"/api/planning/unavailability/{edit_group_block['id']}?version=1",token=dispatcher,expected=204)
changed=request('PUT',edit_path,edit,dispatcher)
assert changed['version']==2 and changed['lesson']['roomId']==rooms[1]
request('PUT',edit_path,edit,dispatcher,409)
request('POST',f"/api/planning/generated-drafts/{draft['id']}/publication-plans/{publication_before_edit['id']}/confirm",token=dispatcher,expected=409)
request('POST','/api/planning/lessons',{'groupId':groups[1],'teacherId':teachers[0],'subjectId':subject,'roomId':rooms[1],'date':'2026-10-05','startsAt':'09:00','endsAt':'10:30','equipmentIds':[equipment]},dispatcher,409)
assert request('GET','/api/planning/lessons',token=dispatcher)==[]
removed_one=request('DELETE',edit_path+'?version=2',token=dispatcher)
assert removed_one['version']==3
assert next(x for x in request('GET','/api/planning/workload',token=dispatcher) if x['id']==calculation_work['id'])['assignedCount']==1
replacement=request('POST','/api/planning/workload-calculation/preview',calculation,dispatcher)
assert len(replacement['placed'])==1 and replacement['alreadyScheduled'][0]['count']==1,replacement
replacement_draft=request('POST',f"/api/planning/workload-calculation/{replacement['calculationId']}/apply",token=dispatcher)
request('PUT',edit_path+'/restore',{'version':3},dispatcher,409)
request('DELETE',f"/api/planning/generated-drafts/{replacement_draft['id']}",token=dispatcher,expected=204)
request('PUT',edit_path+'/restore',{'version':3},dispatcher)
request('DELETE',f"/api/planning/generated-drafts/{draft['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/workload/{calculation_work['id']}?version={updated_calc_work['version']}",token=dispatcher,expected=204)
stream_room=entry('rooms','Аудитория потока',capacity=60,roomType='Лекционная',equipmentIds=[equipment])
stream_work=request('POST','/api/planning/workload',{'version':0,'input':{**work,'from':'2026-10-05','to':'2026-10-05','lessonCount':1}},dispatcher)
group_block={'kind':'groups','resourceId':groups[0],'subgroup':2,'date':'2026-10-05','startsAt':'09:00','endsAt':'10:30','reason':'Практика подгруппы'}
group_block_saved=request('POST','/api/planning/unavailability',{'version':0,'input':group_block},dispatcher)
stream_preview=request('POST','/api/planning/workload-calculation/preview',{'calendarId':created_calendar['id'],'workloadIds':[stream_work['id']]},dispatcher)
assert len(stream_preview['placed'])==1 and stream_preview['placed'][0]['roomId']==stream_room,stream_preview
other_group_block=request('PUT',f"/api/planning/unavailability/{group_block_saved['id']}",{'version':1,'input':{**group_block,'resourceId':groups[1],'subgroup':0}},dispatcher)
blocked_stream=request('POST','/api/planning/workload-calculation/preview',{'calendarId':created_calendar['id'],'workloadIds':[stream_work['id']]},dispatcher)
assert not blocked_stream['placed'] and blocked_stream['unplaced'][0]['count']==1,blocked_stream
group_block_path = f"/api/planning/unavailability/{group_block_saved['id']}"
assert request('GET', group_block_path, token=dispatcher) == other_group_block
request('PUT', group_block_path, {'version': 1, 'input': group_block}, dispatcher, 409)
request('DELETE',f"/api/planning/unavailability/{group_block_saved['id']}?version={other_group_block['version']}",token=dispatcher,expected=204)
request('GET', group_block_path, token=dispatcher, expected=404)
stream_draft=request('POST',f"/api/planning/workload-calculation/{stream_preview['calculationId']}/apply",token=dispatcher)
stream=next(x for x in request('GET','/api/planning/generated-drafts',token=dispatcher) if x['id']==stream_draft['id'])
assert stream['lessons'][0]['participants']==work['participants']
stream_path=f"/api/planning/generated-drafts/{stream_draft['id']}/lessons/{stream_work['id']}/1"
request('DELETE',stream_path+'?version=1',token=dispatcher)
blocked_removed=request('DELETE',f"/api/planning/workload/{stream_work['id']}?version=1",token=dispatcher,expected=409)
assert 'удалённые пары' in blocked_removed['message']
request('PUT',stream_path+'/restore',{'version':2},dispatcher)
request('DELETE',f"/api/planning/generated-drafts/{stream_draft['id']}",token=dispatcher,expected=204)
request('DELETE',f"/api/planning/workload/{stream_work['id']}?version=1",token=dispatcher,expected=204)
request('DELETE',f'/api/catalog/rooms/{stream_room}',token=dispatcher,expected=204)
created.remove(('rooms',stream_room))
a={'groupId':groups[0],'teacherId':teachers[0],'subjectId':subject,'roomId':rooms[0],'date':'2026-10-05','startsAt':'09:00','endsAt':'10:30','equipmentIds':[equipment]}
def save(data, expected=200):return request('POST','/api/planning/lessons',data,dispatcher,expected)
for changes in [{'endsAt':'08:00'},{'date':'1999-10-05'},{'startsAt':'09:00:01'},{'equipmentIds':[-1]}]:save({**a,**changes},400)
for changes in [{'groupId':999999},{'subjectId':1},{'equipmentIds':[999999]}]:save({**a,**changes},409)
# Concurrent requests must not both pass the same conflict check.
with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
    outcomes=list(pool.map(lambda _: request('POST','/api/planning/lessons',a,dispatcher,expected=None),range(2)))
assert sorted(x[0] for x in outcomes)==[200,409],outcomes
first=next(x[1] for x in outcomes if x[0]==200)
# Suggestions use the existing group/subject, find qualified teachers and rooms,
# and exclude occupied group slots without changing the draft.
suggestion={'groupId':groups[0],'subjectId':subject,'date':'2026-10-05',
            'slots':[{'startsAt':'09:00','endsAt':'10:30'},{'startsAt':'10:30','endsAt':'12:00'}],
            'equipmentIds':[equipment]}
request('POST','/api/planning/suggestions',suggestion,student,403)
request('POST','/api/planning/suggestions',{**suggestion,'slots':[{'startsAt':'12:00','endsAt':'10:00'}]},dispatcher,400)
options=request('POST','/api/planning/suggestions',suggestion,dispatcher)
assert len(options['options'])==4 and all(x['startsAt'].startswith('10:30') for x in options['options']),options
assert len(request('GET','/api/planning/lessons',token=dispatcher))==1
save(options['options'][0],200)
save(options['options'][1],409) # Same group became occupied after the preview.
added=next(x for x in request('GET','/api/planning/lessons',token=dispatcher) if x['id']!=first['id'])
request('DELETE',f"/api/planning/lessons/{added['id']}",token=dispatcher,expected=204)
block={'kind':'teachers','resourceId':teachers[0],'date':'2026-10-05','startsAt':'10:30','endsAt':'12:00','reason':'Заседание'}
request('POST','/api/planning/unavailability',{'version':0,'input':block},student,403)
request('POST','/api/planning/unavailability',{'version':0,'input':{**block,'endsAt':'09:00'}},dispatcher,400)
blocked=request('POST','/api/planning/unavailability',{'version':0,'input':block},dispatcher)
limited=request('POST','/api/planning/suggestions',suggestion,dispatcher)
assert len(limited['options'])==2 and all(x['teacherId']==teachers[1] for x in limited['options']),limited
save({**a,'startsAt':'10:30','endsAt':'12:00'},409)
request('DELETE',f"/api/planning/unavailability/{blocked['id']}?version=1",token=dispatcher,expected=204)
publication_block=request('POST','/api/planning/unavailability',{'version':0,'input':{**block,'startsAt':'09:00','endsAt':'10:30'}},dispatcher)
request('POST','/api/planning/publish',token=dispatcher,expected=409)
request('DELETE',f"/api/planning/unavailability/{publication_block['id']}?version=1",token=dispatcher,expected=204)
recurring={**block,'date':'2026-10-05','until':'2026-10-19','weekdays':[1],'excludedDates':['2026-10-12']}
request('POST','/api/planning/unavailability',{'version':0,'input':{**recurring,'weekdays':[]}},dispatcher,400)
request('POST','/api/planning/unavailability',{'version':0,'input':{**recurring,'excludedDates':['2026-10-20']}},dispatcher,400)
weekly= request('POST','/api/planning/unavailability',{'version':0,'input':recurring},dispatcher)
slot_only=[{'startsAt':'10:30','endsAt':'12:00'}]
monday=request('POST','/api/planning/suggestions',{**suggestion,'date':'2026-10-19','slots':slot_only},dispatcher)
exception=request('POST','/api/planning/suggestions',{**suggestion,'date':'2026-10-12','slots':slot_only},dispatcher)
tuesday=request('POST','/api/planning/suggestions',{**suggestion,'date':'2026-10-13','slots':slot_only},dispatcher)
assert len(monday['options'])==2 and all(x['teacherId']==teachers[1] for x in monday['options']),monday
assert len(exception['options'])==4,exception
assert len(tuesday['options'])==4,tuesday
save({**a,'date':'2026-10-19','startsAt':'10:30','endsAt':'12:00'},409)
request('DELETE',f"/api/planning/unavailability/{weekly['id']}?version=1",token=dispatcher,expected=204)
subgroup_block=request('POST','/api/planning/unavailability',{'version':0,'input':{'kind':'groups','resourceId':groups[0],'subgroup':2,'date':'2026-10-12','startsAt':'10:30','endsAt':'12:00','reason':'Подгруппа занята'}},dispatcher)
whole_group=request('POST','/api/planning/suggestions',{**suggestion,'date':'2026-10-12','slots':slot_only},dispatcher)
assert not whole_group['options'],whole_group
save({**a,'date':'2026-10-12','startsAt':'10:30','endsAt':'12:00'},409)
request('DELETE',f"/api/planning/unavailability/{subgroup_block['id']}?version=1",token=dispatcher,expected=204)
# Each resource is checked independently, adjacent times and different dates are allowed.
for field in ['groupId','teacherId','roomId']:
    candidate={**a,'groupId':groups[1],'teacherId':teachers[1],'roomId':rooms[1],field:a[field]}
    result=save(candidate,409);assert 'Пересечение' in result['message']
second=save({**a,'startsAt':'10:30','endsAt':'12:00'})
third=save({**a,'date':'2026-10-06'})
request('PUT',f"/api/planning/lessons/{second['id']}",a,dispatcher,409)
assert next(x for x in request('GET','/api/planning/lessons',token=dispatcher) if x['id']==second['id'])['input']['startsAt'].startswith('10:30')
request('PUT','/api/planning/lessons/999999',a,dispatcher,404)
# Catalogue changes are revalidated at publication; an earlier valid lesson may now be invalid.
room_payload={'name':'Аудитория планирования-0','capacity':20,'roomType':'Лекционная','equipmentIds':[equipment]}
request('PUT',f'/api/catalog/rooms/{rooms[0]}',room_payload,dispatcher)
save({**a,'date':'2026-10-07'},409)
previous=request('GET','/api/public/version')['revision']
request('POST','/api/planning/publish',token=dispatcher,expected=409)
assert request('GET','/api/public/version')['revision']==previous
request('PUT',f'/api/catalog/rooms/{rooms[0]}',{**room_payload,'capacity':30,'equipmentIds':[]},dispatcher)
save({**a,'date':'2026-10-07'},409)
request('POST','/api/planning/publish',token=dispatcher,expected=409)
request('PUT',f'/api/catalog/rooms/{rooms[0]}',{**room_payload,'capacity':30},dispatcher)
revision=request('POST','/api/planning/publish',token=dispatcher)['revision']
assert len(request('GET','/api/public/schedule?group='+urllib.parse.quote('Планирование-0')))==3
# Editing the draft does not affect the frozen public snapshot.
request('DELETE',f"/api/planning/lessons/{third['id']}",token=dispatcher,expected=204)
assert len(request('GET','/api/public/schedule?group='+urllib.parse.quote('Планирование-0')))==3
request('POST',f'/api/planning/publications/{revision}/retry',token=dispatcher)
assert request('GET','/api/public/version')['revision']==revision
request('PUT','/api/internal/snapshot',{'revision':revision,'timeZone':'Europe/Moscow','lessons':[]},base='http://localhost:5103',expected=401)
request('PUT','/api/internal/snapshot',{'revision':revision,'timeZone':'Europe/Moscow','lessons':[]},base='http://localhost:5103',headers={'X-Publish-Key':os.environ['PUBLICATION_KEY']},expected=409)
# Failed delivery retains a retryable immutable version and leaves old data intact.
compose('stop','published')
failed=request('POST','/api/planning/publish',token=dispatcher,expected=503)['revision']
assert not request('GET','/api/planning/publications',token=dispatcher)[0]['delivered']
compose('start','published');wait('/api/public/version')
assert request('GET','/api/public/version')['revision']==revision
request('POST',f'/api/planning/publications/{failed}/retry',token=dispatcher)
assert len(request('GET','/api/public/schedule?group='+urllib.parse.quote('Планирование-0')))==2
request('POST',f'/api/planning/publications/{revision}/retry',token=dispatcher,expected=409)
compose('restart','planning','published');wait('/api/planning/lessons',dispatcher);wait('/api/public/version')
assert next(x for x in request('GET','/api/planning/calendars',token=dispatcher) if x['id']==created_calendar['id'])['version']==2
request('DELETE',f"/api/planning/calendars/{created_calendar['id']}?version=2",token=dispatcher,expected=204)
assert next(x for x in request('GET','/api/planning/workload',token=dispatcher) if x['id']==created_work['id'])['version']==2
request('DELETE',f"/api/planning/workload/{created_work['id']}?version=2",token=dispatcher,expected=204)
assert len(request('GET','/api/planning/lessons',token=dispatcher))==2
assert request('GET','/api/public/version')['revision']==failed
# A deleted reference blocks new publication but cannot invalidate a published snapshot.
request('DELETE',f'/api/catalog/groups/{groups[0]}',token=dispatcher,expected=204)
created.remove(('groups',groups[0]))
request('POST','/api/planning/publish',token=dispatcher,expected=409)
assert len(request('GET','/api/public/schedule?group='+urllib.parse.quote('Планирование-0')))==2
for lesson in request('GET','/api/planning/lessons',token=dispatcher):request('DELETE',f"/api/planning/lessons/{lesson['id']}",token=dispatcher,expected=204)
request('POST','/api/planning/publish',token=dispatcher,expected=409)
assert request('GET','/api/public/version')['revision']==failed
assert len(request('GET','/api/public/schedule?group='+urllib.parse.quote('Планирование-0')))==2
# Leave two real published lessons for the final independent-read outage test.
data=request('GET','/api/catalog/snapshot',token=dispatcher)
group=next(x for x in data['groups'] if x['name']=='ИС-21')
room=next(x for x in data['rooms'] if x['capacity']>=group['studentCount'])
teacher=next(x for x in data['teachers'] if x['subjectIds'] and x['id'] not in teachers)
base={**a,'date':'2026-11-05','groupId':group['id'],'teacherId':teacher['id'],'subjectId':teacher['subjectIds'][0],'roomId':room['id'],'equipmentIds':[]}
save(base);save({**base,'startsAt':'10:30','endsAt':'12:00'})
request('POST','/api/planning/publish',token=dispatcher)
# Remove temporary fixtures in dependency order.
for kind in ['rooms','teachers','groups','equipment','subjects']:
    for item_kind, identity in created:
        if item_kind==kind:request('DELETE',f'/api/catalog/{kind}/{identity}',token=dispatcher,expected=204)
print('Planning conflicts, races, roles, validation, frozen snapshots, retry, stale delivery, empty publication and restart passed')
