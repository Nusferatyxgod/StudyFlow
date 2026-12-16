"""Run only on the separate Windows QA project (28080 / 25103), never the user's 18080."""
import json
import pathlib
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

if len(sys.argv)!=2 or not (root:=pathlib.Path(sys.argv[1])).name=='StudyFlow-bootstrap-qa':
    raise SystemExit('Specify the isolated StudyFlow-bootstrap-qa folder')
base='http://127.0.0.1:28080'
published='http://127.0.0.1:25103'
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
snapshot=lambda:request('GET',published+'/api/internal/snapshot',internal=True)
before=snapshot()
rev=before['revision']
n=len(before['lessons'])
assert n==338628 and rev>=1,(n,rev)
assert request('GET',base+'/api/planning/lessons',token=admin)==[]
request('POST',base+'/api/planning/publish',token=admin,expected=409)
name='\u0412\u0418\u042131'
group_path=base+'/api/public/schedule?'+urllib.parse.urlencode({'group':name})
group=request('GET',group_path)
assert len(group)>20
pair=next(row for row in group if row['date']<'2098' and row.get('replacementStatus')!='cancelled')
edit=base+f"/api/planning/published-lessons/{pair['id']}/move"
busy_days={row['date'] for row in before['lessons']}
free_date=next(d for i in range(1,29) if (d:=f'2099-12-{i:02d}') not in busy_days)
target={'revision':rev,'date':free_date,'startsAt':'08:10','endsAt':'09:35'}
request('PUT',edit,target,expected=401)
request('PUT',edit,target,token=student,expected=403)
request('PUT',edit,{**target,'endsAt':'08:00'},token=admin,expected=400)
request('PUT',edit,{**target,'revision':rev+1},token=admin,expected=409)
request('PUT',base+'/api/planning/published-lessons/9999999/move',target,token=admin,expected=404)
collision=next(row for row in group if row['id']!=pair['id'] and row.get('replacementStatus')!='cancelled'
               and (row['date'],row['startsAt'],row['endsAt']) != (pair['date'],pair['startsAt'],pair['endsAt'])
               and (not row.get('participants') or row['participants'][0]['subgroup']==0))
request('PUT',edit,{'revision':rev,**{k:collision[k] for k in ('date','startsAt','endsAt')}},token=admin,expected=409)
assert request('POST',edit+'-preview',target,token=admin)['revision']==rev
assert request('GET',base+'/api/public/version')['revision']==rev
assert request('GET',group_path)==group
print('Empty draft, access, invalid slot, stale revision, missing pair, collision: blocked',flush=True)
start=time.monotonic()
moved=request('PUT',edit,target,token=admin)
print('One published correction:',round(time.monotonic()-start,2),'seconds',flush=True)
after=snapshot()
assert after['revision']==moved['revision']>rev
assert after.get('notice')==before.get('notice') and after.get('groups')==before.get('groups')
assert len(after['lessons'])==n
changes=[(a,b) for a,b in zip(before['lessons'],after['lessons'],strict=True) if a!=b]
assert len(changes)==1
old,new=changes[0]
assert old['id']==new['id']==pair['id']
for key in ('date','startsAt','endsAt'):assert new[key]==target[key]
assert new['movedFrom']=={key:old[key] for key in ('date','startsAt','endsAt')}
for key in old.keys()-{'date','day','startsAt','endsAt','weekType','pairNumber','movedFrom'}:assert new[key]==old[key]
search=base+'/api/public/search?'+urllib.parse.urlencode({'kind':'groups','resource':name,'from':target['date'],'to':target['date']})
assert any(item['id']==pair['id'] for item in request('GET',search)['lessons'])
request('PUT',edit,target,token=admin,expected=409)
assert request('GET',base+'/api/public/version')['revision']==after['revision']
assert request('GET',base+'/api/planning/lessons',token=admin)==[]
print('Verified:',n-1,'unchanged pairs, one changed, groups and notice preserved; search updated and duplicate blocked',flush=True)
