"""Measure archive publication on a memory-capped, exclusively disposable service."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import http.client
import json
from pathlib import Path
import subprocess
import time
from urllib.parse import quote

NAME = 'studyflow-publication-memory-qa-app'
PORT = 63083

def env(key):
    data = subprocess.run(['docker','inspect','--format','{{json .Config.Env}}',NAME],capture_output=True,check=True)
    return next(x.split('=',1)[1] for x in json.loads(data.stdout) if x.startswith(key+'='))

def request(method, uri, obj=None, key='', timeout=240, headers=None):
    if isinstance(obj,Path):
        with obj.open('rb') as handle:
            return request(method,uri,handle,key,timeout,{'Content-Length':str(obj.stat().st_size),**(headers or {})})
    conn=http.client.HTTPConnection('127.0.0.1',PORT,timeout=timeout)
    try:
        extra=headers or {}
        if key: extra={**extra,'X-Publish-Key':key}
        if obj is not None:
            extra={**extra,'Content-Type':'application/json'}
            if isinstance(obj,(dict,list)): obj=json.dumps(obj,ensure_ascii=False).encode()
        conn.request(method,uri,body=obj,headers=extra)
        reply=conn.getresponse()
        return reply.status,reply.read(),dict(reply.getheaders())
    finally: conn.close()

def build(file,count,rev,base,changed=False):
    with file.open('w',encoding='utf-8',newline='\n') as out:
        out.write('{"revision":'+str(rev)+',"timeZone":"Europe/Moscow"')
        if base is not None:out.write(',"baseRevision":'+str(base))
        out.write(',"notice":"Тестовое расписание","groups":["Резервная группа"],"lessons":[')
        for i in range(1,count+1):
            if i>1:out.write(',')
            item=dict(id=i,group=f'ГР-{i%173:03}',day='14.09.2027',date='2027-09-14',
                      startsAt='08:30',endsAt='10:05',room=f'А-{i%320+1}',teacher=f'Преподаватель {i%1500}',
                      subject='Изменённая дисциплина' if changed and i==1 else f'Дисциплина {i%400}')
            out.write(json.dumps(item,ensure_ascii=False,separators=(',',':')))
        out.write(']}')


class UpdatedArchive:
    """A streaming sink that changes just the header and the first test row."""
    def __init__(self, sink):
        self.sink=sink
        self.writes=0

    def write(self, data):
        if self.writes==0:
            end=data.index(b',"lessons":[')
            head=json.loads(data[:end]+b'}')
            head.update(revision=2,baseRevision=1)
            data=json.dumps(head,ensure_ascii=False,separators=(',',':')).encode()[:-1]+data[end:]
        elif self.writes==1:
            row=json.loads(data)
            assert row['id']==1
            row['subject']='Изменённая дисциплина'
            data=json.dumps(row,ensure_ascii=False,separators=(',',':')).encode()
        self.writes+=1
        self.sink.write(data)

def fingerprint():
    raw=subprocess.run(['docker','exec','studyflow-publication-memory-qa-db','psql','-U','studyflow','-AtX','-v','ON_ERROR_STOP=1','-d','published','-c',
        "select count(*),md5(string_agg(md5(payload::text),'' order by id)) from public_search_lessons where id<>1"],
        check=True,capture_output=True,timeout=60).stdout.decode().strip()
    return raw

def memory():
    raw=subprocess.run(['docker','exec',NAME,'cat','/proc/1/status'],capture_output=True,check=True).stdout.decode()
    return {line.split(':',1)[0]:int(line.split()[1]) for line in raw.splitlines() if line.startswith(('VmHWM:','VmRSS:'))}

def main(args):
    labels=json.loads(subprocess.run(['docker','inspect','--format','{{json .Config.Labels}}',NAME],capture_output=True,check=True).stdout)
    ports=json.loads(subprocess.run(['docker','inspect','--format','{{json .HostConfig.PortBindings}}',NAME],capture_output=True,check=True).stdout)
    assert labels.get('studyflow.audit')=='publication-memory' and ports['8080/tcp']==[{'HostIp':'127.0.0.1','HostPort':str(PORT)}]
    key=env('Publication__Key')
    endpoint='/api/internal/snapshot'
    version='/api/public/version'

    def rev():
        code,body,_=request('GET',version,timeout=8)
        assert code==200
        return json.loads(body)['revision']

    if args.phase=='before':
        assert rev()==0
        if args.archive:
            from dgtu_public_archive import verify
            with args.payload.open('wb') as target:
                report=verify(args.archive,target)
            assert report['rows']==args.rows
        else:
            build(args.payload,args.rows,1,0)
        start=time.monotonic()
        result=request('PUT',endpoint,args.payload,key)
        assert result[0]==200,result[:2]
        assert rev()==1
        code,body,_=request('GET','/api/public/search?kind=groups&page=1')
        assert code==200 and json.loads(body)['total']==args.rows
        checksum=subprocess.run(['docker','exec','studyflow-publication-memory-qa-db','psql','-U','studyflow','-AtX','-v','ON_ERROR_STOP=1','-d','published','-c','select checksum from public_snapshot'],
            check=True,capture_output=True,timeout=60).stdout.decode().strip()
        print(json.dumps({'phase':args.label,'operation':'new archive','rows':args.rows,'inputBytes':args.payload.stat().st_size,'checksum':checksum,
              'seconds':round(time.monotonic()-start,3),**memory()}),flush=True)
        return
    if args.phase in ('rollback','reopen'):
        notice='Обновлено предыдущей версией службы'
        if args.phase=='rollback':
            assert not args.archive and args.rows<=10000 and rev()==2
            updated=args.payload.with_name(args.payload.stem+'-after.json')
            snapshot=json.loads(updated.read_text(encoding='utf-8'))
            snapshot.update(revision=3,baseRevision=2,notice=notice)
            status,reply,_=request('PUT',endpoint,snapshot,key)
            assert status==200,(status,reply)
        assert rev()==3
        status,body,_=request('GET','/api/public/notice')
        assert status==200 and json.loads(body)['notice']==notice
        print(json.dumps({'phase':args.phase,'revision':3,'previousBinaryCanPublish':True,'noticeVisible':True}),flush=True)
        return
    assert rev()==1
    status,body,_=request('GET','/api/public/notice')
    assert status==200 and json.loads(body)['notice']
    # The canonical digest from the previous binary must still accept an exact retry.
    assert request('PUT',endpoint,args.payload,key)[0]==200 and rev()==1
    assert request('PUT',endpoint,{'revision':1,'timeZone':'Europe/Moscow','baseRevision':0,'lessons':[]},key)[0]==409
    assert request('PUT',endpoint,{},'incorrect')[0]==401
    assert request('PUT',endpoint,b'{',key)[0]==400
    assert rev()==1
    previous=fingerprint()
    # Pause an approved test upload after its first JSON byte to verify one active publisher.
    conn=http.client.HTTPConnection('127.0.0.1',PORT,timeout=6)
    conn.putrequest('PUT',endpoint)
    conn.putheader('X-Publish-Key',key)
    conn.putheader('Content-Type','application/json')
    conn.putheader('Content-Length','128')
    conn.endheaders()
    conn.send(b'{')
    time.sleep(.45)
    try:
        code,_,headers=request('PUT',endpoint,{},key,timeout=5)
        assert code==503,code
        assert headers.get('Retry-After')=='3',headers
    finally:
        conn.close()
    # The abandoned upload must release the gate.
    for _ in range(25):
        code,_,_=request('PUT',endpoint,b'{',key,timeout=5)
        if code==400:break
        assert code==503,code
        time.sleep(.2)
    else: raise RuntimeError('Publication slot remained in use after disconnect.')
    assert rev()==1
    # A full replacement with one changed lesson must not modify the other rows.
    after=args.payload.with_name(args.payload.stem+'-after.json')
    if args.archive:
        from dgtu_public_archive import verify
        with after.open('wb') as target:
            report=verify(args.archive,UpdatedArchive(target))
        assert report['rows']==args.rows
    else:
        build(after,args.rows,2,1,changed=True)
    start=time.monotonic()
    result=request('PUT',endpoint,after,key)
    assert result[0]==200,result[:2]
    assert rev()==2
    assert fingerprint()==previous and int(previous.split('|',1)[0])==args.rows-1
    code,data,_=request('GET','/api/public/search?kind=groups&q='+quote('Изменённая дисциплина'))
    assert code==200 and json.loads(data)['total']==1
    assert request('PUT',endpoint,args.payload,key)[0]==409 and rev()==2
    leaked=subprocess.run(['docker','exec',NAME,'sh','-c','find /tmp -maxdepth 1 -name "studyflow-snapshot-*" -print'],capture_output=True,check=True).stdout.strip()
    assert not leaked,leaked
    print(json.dumps({'phase':'after','operation':'archive update and verified projection','unchangedRows':args.rows-1,
                      'seconds':round(time.monotonic()-start,3),**memory(),'identicalRetry':200,'staleRetry':409,
                      'concurrentWriter':503,'disconnectReleasesSlot':True,'temporaryFilesLeft':0}),flush=True)

if __name__=='__main__':
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('phase',choices=['before','after','rollback','reopen'])
    p.add_argument('payload',type=Path)
    p.add_argument('--rows',type=int,default=338628)
    p.add_argument('--label',default='before')
    p.add_argument('--archive',type=Path)
    main(p.parse_args())
