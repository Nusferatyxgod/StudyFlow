"""Acceptance test on the dedicated Windows QA stack. Never writes to the user stack."""
import json
import pathlib
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

if len(sys.argv)!=2 or (root:=pathlib.Path(sys.argv[1])).name!='StudyFlow-final-qa':
    raise SystemExit('Specify the isolated StudyFlow-final-qa folder')
base='http://127.0.0.1:38080'
public_internal='http://127.0.0.1:35103'
settings=dict(line.split('=',1) for line in (root/'.env').read_text(encoding='utf-8-sig').splitlines() if '=' in line)
def request(method,url,body=None,token=None,internal=False,expected=200):
    headers={'Content-Type':'application/json'}
    if token:headers['Authorization']='Bearer '+token
    if internal:headers['X-Publish-Key']=settings['PUBLICATION_KEY']
    req=urllib.request.Request(url,method=method,headers=headers,data=None if body is None else json.dumps(body).encode())
    try:
        with urllib.request.urlopen(req,timeout=300) as r: status,data=r.status,r.read()
    except urllib.error.HTTPError as e: status,data=e.status,e.read()
    assert status==expected,(url,status,data[:600])
    return json.loads(data) if data else None

login=lambda user, key:request('POST',base+'/api/auth/login',{'login':user,'password':settings[key]})['token']
admin=login('dispatcher','DISPATCHER_PASSWORD')
student=login('student','STUDENT_PASSWORD')
snapshot=lambda:request('GET',public_internal+'/api/internal/snapshot',internal=True)
version=lambda:request('GET',base+'/api/public/version')['revision']
edit=base+'/api/planning/published-changes/'
original=snapshot()
rev=original['revision']
n=len(original['lessons'])
assert n==338628 and rev>=1,(n,rev)
groups0=request('GET',base+'/api/public/groups')
baseline={l['id']:l for l in original['lessons']}
historical_dates={p['date'] for p in baseline.values()}
assert not historical_dates.intersection({'2098-01-03','2098-01-04','2098-01-05'})
tag='QA '+uuid.uuid4().hex[:8]
def create(kind,data):return request('POST',base+'/api/catalog/'+kind,data,admin,expected=201)
group=create('groups',{'name':tag+' group','studentCount':16})
subject=create('subjects',{'name':tag+' subject'})
teacher=create('teachers',{'name':tag+' teacher','subjectIds':[subject['id']]})
equipment=create('equipment',{'name':tag+' PC'})
room=create('rooms',{'name':tag+' room','capacity':24,'roomType':'\u041b\u0430\u0431\u043e\u0440\u0430\u0442\u043e\u0440\u0438\u044f','equipmentIds':[equipment['id']],'equipmentKnown':True})
template={'groupId':group['id'],'subjectId':subject['id'],'teacherId':teacher['id'],'roomId':room['id'],
          'date':'2098-01-03','startsAt':'09:00','endsAt':'10:35','equipmentIds':[equipment['id']]}
request('POST',base+'/api/planning/publish',token=admin,expected=409)
request('POST',edit+'preview',{'revision':rev,'operation':'add','lesson':template},token=student,expected=403)
def apply(op):
    r0=version()
    change={'revision':r0,**op}
    started=time.monotonic()
    assert request('POST',edit+'preview',change,admin)['revision']==r0
    assert version()==r0
    done=request('POST',edit+'confirm',change,admin)
    assert version()==done['revision']>r0
    print(op['operation'],'preview + confirmation:',round(time.monotonic()-started,2),'seconds',flush=True)
    return change
url=base+'/api/public/schedule?'+urllib.parse.urlencode({'group':group['name']})
assert request('GET',url)==[]
request('POST',edit+'preview',{'revision':rev,'operation':'add','lesson':{**template,'equipmentIds':[2147483647]}},admin,expected=409)
unknown=create('groups',{'name':tag+' unknown size'})
unknown_op={'revision':rev,'operation':'add','lesson':{**template,'groupId':unknown['id']}}
request('POST',edit+'preview',unknown_op,admin,expected=409)
assert request('POST',edit+'preview',{**unknown_op,'allowUnknownCapacity':True},admin)['warnings']
small=create('rooms',{'name':tag+' too small','capacity':2})
request('POST',edit+'preview',{'revision':rev,'operation':'add','allowUnknownCapacity':True,
        'lesson':{**template,'roomId':small['id'],'equipmentIds':[]}},admin,expected=409)
stale=apply({'operation':'add','lesson':template})
a,=request('GET',url)
request('POST',edit+'confirm',stale,admin,expected=409)
request('POST',edit+'preview',{'revision':version(),'operation':'add','lesson':template},admin,expected=409)
apply({'operation':'add','lesson':{**template,'date':'2098-01-04','startsAt':'11:30','endsAt':'12:50'}})
a,b=request('GET',url)
apply({'operation':'swap','lessonId':a['id'],'otherLessonId':b['id']})
b1,a1=request('GET',url)
assert a1['id']==a['id'] and b1['id']==b['id']
for field in ('date','startsAt','endsAt'):assert a1[field]==b[field] and b1[field]==a[field]
for field in ('group','room','teacher','subject','originKey'):assert a1[field]==a[field] and b1[field]==b[field]
apply({'operation':'remove','lessonId':b['id']})
assert request('GET',url)==[a1]
final=snapshot()
assert len(final['lessons'])==n+1
assert {l['id']:l for l in final['lessons'] if l['id'] in baseline}==baseline
assert final.get('notice')==original.get('notice')
assert set(groups0).issubset(request('GET',base+'/api/public/groups'))
search=base+'/api/public/search?'+urllib.parse.urlencode({'kind':'groups','resource':group['name']})
assert request('GET',search)['lessons']==[a1]
assert request('GET',base+'/api/planning/lessons',token=admin)==[]
print('PASS: add twice, atomic swap, remove, stale and colliding changes blocked; all',n,'archive lessons unchanged',flush=True)
