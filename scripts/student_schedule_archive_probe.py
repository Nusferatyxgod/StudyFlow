"""Measure read latency and verify archive preservation on a disposable StudyFlow stack."""
import argparse
import gzip
import ipaddress
import json
import os
import statistics
import subprocess
import time
import urllib.parse
import urllib.request
from itertools import zip_longest
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("mode", choices=("before", "after", "restart", "observe", "compare"))
parser.add_argument("--isolated-test", action="store_true", required=True)
parser.add_argument("--origin", default="http://127.0.0.1:8080")
parser.add_argument("--output", type=Path, required=True)
parser.add_argument("--archive", type=Path, default=Path("database/snapshots/dgtu-2026-11-09.named.jsonl.gz"))
args = parser.parse_args()
mode = args.mode
uri = urllib.parse.urlsplit(args.origin)
assert uri.scheme == "http" and ipaddress.ip_address(uri.hostname).is_loopback
assert ipaddress.ip_address(os.environ.get("PGHOST","127.0.0.1")).is_loopback
base = args.origin.rstrip("/")
run = args.output
run.mkdir(parents=True, exist_ok=True)
client = urllib.request.build_opener(urllib.request.ProxyHandler({}))
def fetch(path):
    with client.open(base + '/api/public/' + path, timeout=30) as resp:
        return json.load(resp)

def sql(db, query):
    return subprocess.check_output(['psql','-XAt','-v','ON_ERROR_STOP=1','-d',db,'-c',query],text=True).strip()

archive_path = args.archive
with gzip.open(archive_path,'rt',encoding='utf-8') as ar:
    next(ar)
    known = next(json.loads(l) for l in ar if json.loads(l).get('date') and json.loads(l).get('group'))
def search_paths():
    a=urllib.parse.urlencode(dict(kind='groups',resource=known['group'],page=1))
    b=urllib.parse.urlencode(dict(kind='groups',from_=known['date'],to=known['date'],page=1)).replace('from_', 'from')
    return ['search?'+a, 'search?'+b, 'search?kind=groups&page=1']

def timed(path):
    start=time.monotonic()
    value=fetch(path)
    return (round((time.monotonic()-start)*1000,1), value)
paths = search_paths()
if mode=='observe':
    i=0
    while True:
        t=time.monotonic()
        try:
            ms,out=timed(paths[i%len(paths)])
            print(json.dumps({'t':t,'type':i%len(paths),'ms':ms,'total':out['total']}),flush=True)
        except Exception as err:
            print(json.dumps({'t':t,'type':i%len(paths),'failure':type(err).__name__}),flush=True)
        i+=1
        time.sleep(.65)

if mode in ('before','after','restart'):
    assert fetch('version')['revision'] == (1 if mode=='before' else 2)
    extra = 'search?kind=groups&resource=quality-archive-overlay-10k-groups-000&page=1'
    paths = paths + ([extra] if mode != 'before' else [])
    timings=[]
    for j,path in enumerate(paths):
        fetch(path)  # Warm the read path; do not include this call.
        received = [timed(path) for _ in range(20)]
        ms=sorted(d[0] for d in received)
        counts={d[1]['total'] for d in received}
        assert len(counts)==1
        if j==2: assert counts==({338628} if mode=='before' else {348628})
        if j==3: assert counts=={100}
        timings.append(dict(query=['historicGroup','historicDay','allRows','newGroup'][j],p50=statistics.median(ms),p95=ms[18],n=20,rows=next(iter(counts))))
    digest=sql('published','SELECT md5(string_agg(md5(payload::text),\'\' ORDER BY id)) FROM public_search_lessons')
    if mode=='after':
        (run/'expected.sha').write_text(digest)
        assert sql('planning',"SELECT jsonb_array_length(payload->'approvedExceptions') FROM generated_publication_plans WHERE publication_revision=2")=='5000'
    if mode=='restart':
        assert digest==(run/'expected.sha').read_text()
        assert sql('planning','SELECT delivered FROM publications WHERE revision=2')=='t'
    print(json.dumps(dict(case=mode,timings=timings,checksum=digest,unit='ms')),flush=True)
    raise SystemExit()

if mode=='compare':
    with gzip.open(archive_path,'rt',encoding='utf-8') as archive:
        next(archive)
        cmd=['psql','-XAt','-v','ON_ERROR_STOP=1','-d','published','-c',
             'SELECT payload::text FROM public_search_lessons WHERE id BETWEEN 1 AND 338628 ORDER BY id']
        with subprocess.Popen(cmd,stdout=subprocess.PIPE,text=True,encoding='utf-8') as process:
            checked=0
            for expected,actual in zip_longest(archive, process.stdout):
                assert expected is not None and actual is not None
                assert {k:v for k,v in json.loads(expected).items() if v is not None}==json.loads(actual),f'Historic row {checked+1} changed'
                checked+=1
            assert process.wait()==0 and checked==338628
    print(json.dumps(dict(case="historic-row-compare",exactUnchangedRows=checked)),flush=True)
