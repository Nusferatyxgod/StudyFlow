"""Black-box reliability checks for a disposable copy of StudyFlow, never port 18080."""
import argparse
import concurrent.futures as cf
import json
from pathlib import Path
import subprocess
import time
import urllib.parse as up
import urllib.request as ur
from urllib.error import HTTPError, URLError
import uuid

BASE = 'http://127.0.0.1:48080'
PROJECT = 'studyflow-codex-fixes-qa'
OPENER = ur.build_opener(ur.ProxyHandler({}))
RUN = uuid.uuid4().hex[:8]
checks = []

def docker(*args):
    out = subprocess.run(['docker', *args], capture_output=True, check=True, timeout=160)
    return out.stdout.decode('utf-8','replace').strip()

def port(path, method='GET', obj=None, token=None, timeout=150):
    headers = {'Content-Type':'application/json'}
    if token: headers['Authorization'] = 'Bearer ' + token
    data = json.dumps(obj).encode() if obj is not None else (b'' if method=='POST' else None)
    request = ur.Request(BASE + '/api/' + path,data,headers,method=method)
    try:
        with OPENER.open(request,timeout=timeout) as r:
            raw=r.read()
            return r.status, json.loads(raw) if raw else None
    except HTTPError as err:
        raw = err.read()
        try: return err.code, json.loads(raw)
        except (ValueError,TypeError): return err.code,None

def ok(path, method='GET', obj=None, token=None, status=200):
    code,data=port(path,method,obj,token)
    assert code==status,(path,method,code,status)
    return data

def passed(label, **details):
    row={'check':label,'outcome':'passed',**details}
    checks.append(row)
    print(json.dumps(row,ensure_ascii=False),flush=True)

def ready(path):
    for _ in range(45):
        try:
            if port(path,timeout=3)[0]==200:return
        except (OSError,URLError,TimeoutError):pass
        time.sleep(1)
    raise RuntimeError('Test service did not return: '+path)

def snapshot():
    query = "select count(*) || ':' || md5(string_agg(md5(to_jsonb(t)::text), '' order by to_jsonb(t)::text)) from public_search_lessons t"
    return docker('exec',PROJECT+'-published-db-1','psql','-XAt','-v','ON_ERROR_STOP=1','-U','studyflow','-d','published','-c',query)

def credential(key):
    vals=json.loads(docker('inspect','--format','{{json .Config.Env}}',PROJECT+'-identity-1'))
    return next(x.split('=',1)[1] for x in vals if x.startswith(key+'='))

def login(role):
    key={'dispatcher':'Bootstrap__DispatcherPassword','student':'Bootstrap__StudentPassword'}[role]
    result=ok('auth/login','POST',{'login':role,'password':credential(key)})
    assert result['user']['role']==role
    return result['token']

def main():
    web = json.loads(docker('inspect','--format','{{json .HostConfig.PortBindings}}',PROJECT+'-web-1'))
    assert web['80/tcp']==[{'HostIp':'127.0.0.1','HostPort':str(up.urlparse(BASE).port)}]
    ready('public/version')
    rev = ok('public/version')['revision']
    original = snapshot()
    initial_count = int(original.split(':',1)[0])
    assert initial_count > 0 and rev > 0,(initial_count,rev)
    dispatcher, second, student=login('dispatcher'),login('dispatcher'),login('student')
    for path in ('catalog/rooms','planning/calendars','auth/admin/teachers'):
        ok(path,status=401)
        ok(path,token=student,status=403)
    ok('auth/admin/teachers',token=dispatcher,status=403)
    ok('catalog/rooms',token=dispatcher)
    assert ok('public/version')['revision']==rev
    passed('Role boundaries and public read-only access',checks=8)

    if initial_count >= 338_628:
        paths=[
            'kind=groups&page=1','kind=groups&q='+up.quote('ВИС31'),
            'kind=rooms&resource=1-398','kind=groups&q='+up.quote('управление данными'),
            'kind=groups&from=2026-12-05&to=2026-12-05&page=2',
        ]
        baseline={p:ok('public/search?'+p) for p in paths}
        assert baseline[paths[1]]['total']>0 and baseline[paths[3]]['total']>0
        def read_case(p):
            start=time.monotonic(); data=ok('public/search?'+p)
            assert data==baseline[p],p
            return time.monotonic()-start
        with cf.ThreadPoolExecutor(12) as pool:
            elapsed=sorted(pool.map(read_case,paths*12))
        passed('Concurrent archive search matches complete reference pages',requests=len(elapsed),p95_ms=round(elapsed[56]*1000),max_ms=round(elapsed[-1]*1000))

    def create(kind,data):
        return ok('catalog/'+kind,'POST',data,dispatcher,201)['id']
    tag='Audit-'+RUN
    sub=create('subjects',{'name':tag})
    group=create('groups',{'name':tag,'studentCount':30})
    teacher=create('teachers',{'name':tag,'subjectIds':[sub]})
    item=create('equipment',{'name':tag})
    room=create('rooms',{'name':tag,'capacity':35,'roomType':'Лаборатория','equipmentKnown':True,'equipmentIds':[item]})
    lesson={'subjectId':sub,'groupId':group,'teacherId':teacher,'roomId':room,'date':'2099-07-14',
            'startsAt':'09:00','endsAt':'10:35','equipmentIds':[item]}
    def body(revision,t1,t2):
        return {'revision':revision,'operation':'add','lesson':dict(lesson,startsAt=t1,endsAt=t2)}
    action='planning/published-changes/'
    initial=ok('public/version')['revision']
    first=body(initial,'09:00','10:35')
    other=body(initial,'11:00','12:35')
    ok(action+'preview','POST',first,dispatcher)
    ok(action+'preview','POST',other,second)
    assert snapshot()==original and ok('public/version')['revision']==initial
    ok(action+'confirm','POST',first,student,403)
    with cf.ThreadPoolExecutor(2) as pool:
        jobs=[pool.submit(port,action+'confirm','POST',first,dispatcher),
              pool.submit(port,action+'confirm','POST',other,second)]
        observed=sorted(j.result()[0] for j in jobs)
    assert observed==[200,409],observed
    group_path='public/schedule?group='+up.quote(tag)
    rows=ok(group_path)
    assert len(rows)==1 and rows[0]['subject']==tag
    after=ok('public/version')['revision']
    ok(action+'confirm','POST',first,dispatcher,409)
    ok(action+'confirm','POST',other,second,409)
    assert ok('public/version')['revision']==after
    passed('Concurrent dispatchers and stale retry',outcomes=observed,rows=len(rows))

    # These are disposable test services only. Never stop the live 18080 app.
    faults=['planning','radar']
    try:
        for service in faults:
            docker('stop','-t','5',PROJECT+'-'+service+'-1')
        assert ok('public/version')['revision']==after
        assert ok(group_path)==rows
        ok('planning/calendars',token=dispatcher,status=502)
    finally:
        for service in faults:docker('start',PROJECT+'-'+service+'-1')
    for _ in range(25):
        if port('planning/calendars',token=dispatcher,timeout=3)[0]==200:break
        time.sleep(1)
    else: raise RuntimeError('Planning did not recover')
    assert ok(group_path)==rows
    passed('Read-only timetable survives Planning and Radar outages')

    failure=body(after,'13:00','14:35')
    try:
        docker('stop','-t','5',PROJECT+'-published-1')
        status,result=port(action+'confirm','POST',failure,dispatcher,timeout=90)
        assert status>=500,status
    finally:
        docker('start',PROJECT+'-published-1')
        ready('public/version')
    assert ok('public/version')['revision']==after and ok(group_path)==rows
    passed('Publication unavailable: no false success or partially published pair',response_status=status)

    ok(action+'confirm','POST',{'revision':after,'operation':'remove','lessonId':rows[0]['id']},dispatcher)
    assert ok(group_path)==[]
    assert snapshot()==original
    passed('All unrelated archive rows remain byte-equivalent in projection',active_rows=initial_count)
    ok('auth/logout','POST',token=student,status=204)
    ok('auth/session',token=student,status=401)
    for t in (dispatcher,second): ok('auth/logout','POST',token=t,status=204)
    passed('Logged-out session no longer accesses its account')

if __name__=='__main__':
    cli=argparse.ArgumentParser(description=__doc__)
    mode=cli.add_mutually_exclusive_group(required=True)
    mode.add_argument('--small',action='store_true',help='Use only the small disposable copy on port 58080')
    mode.add_argument('--dedicated-archive',action='store_true',help='Use a dedicated host with the archive QA on port 48080')
    opts=cli.parse_args()
    if opts.small:
        BASE='http://127.0.0.1:58080'
        PROJECT='studyflow-roomtype-qa'
    else:
        running=set(docker('ps','--format','{{.Label "com.docker.compose.project"}}').splitlines())
        other={p for p in running if p.startswith('studyflow') and p != PROJECT}
        if other:
            cli.error('Archive audit needs a dedicated Docker engine; other StudyFlow project containers are running.')
    out = Path.home() / 'AppData/Local/Temp' / ('studyflow-audit-'+RUN+'.json')
    try:
        main()
    finally:
        out.write_text(json.dumps(checks,ensure_ascii=False,indent=2),encoding='utf-8')
        print('AUDIT_REPORT='+str(out),flush=True)
