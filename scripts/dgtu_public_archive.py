"""Export, verify and optionally load only public DGTU timetable fields into a fresh local instance."""
import argparse
import collections
from contextlib import closing
import datetime as dt
import gzip
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import sqlite3
import tempfile
import uuid

ROOT = Path(__file__).resolve().parents[1]
ARCHIVE = ROOT / 'database/snapshots/dgtu-2026-11-09.public.jsonl.gz'
SCHEMA = 'studyflow-public-archive-v1'
LIMIT = 500_000
SAFE_CONTACT = re.compile(r'(?i)[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}|(?:\+7|8)[\s(-]*\d{3}[\s)-]*\d{3}[\s-]*\d{2}[\s-]*\d{2}|https?://')
LESSON_KEYS = {'id','group','day','date','startsAt','endsAt','subject','teacher','room','participants','weekType','pairNumber','isReplacement'}
TEACHER_LABEL = re.compile(r'Преподаватель [0-9]{4,}')
SOURCE_WEEK = re.compile(r'[0-9]{1,3}')
def line(value):
    return (json.dumps(value, ensure_ascii=False, separators=(',', ':')) + '\n').encode('utf-8')

def safe(value):
    value = (value or '').strip()
    if SAFE_CONTACT.search(value):
        return ''
    return value

def export(source, output, keep_teacher_names=False):
    if not source.is_file() or output.exists():
        raise ValueError('Input must be an existing SQLite file and output must not exist')
    with sqlite3.connect(source.resolve().as_uri()+'?mode=ro&immutable=1', uri=True) as db:
        groups_by_id = {i: safe(name) for i,name in db.execute('select id,name_source from groups')}
        if not groups_by_id or not all(groups_by_id.values()):
            raise ValueError('Missing or non-public group label')
        groups = sorted(set(groups_by_id.values()))
        count, start, end = db.execute('select count(*),min(date_source),max(date_source) from lessons').fetchone()
        teachers = {}
        output.parent.mkdir(parents=True, exist_ok=True)
        with output.open('xb') as raw, gzip.GzipFile(filename='', mode='wb', fileobj=raw, mtime=0) as pack:
            pack.write(line({'schema':SCHEMA,'source':'https://edu.donstu.ru/','snapshotDate':'2026-11-09',
                             'rowCount':count,'firstDate':start[:10],'lastDate':end[:10],'groups':groups,
                             'timeZone':'Europe/Moscow','teachersAnonymized':not keep_teacher_names}))
            query=('select group_id,date_source,starts_at_source,ends_at_source,subject_source,teacher_full_name_source,'
                   'teacher_source,room_source,subgroup_source,week_type_source,pair_number_source,replacement_source '
                   'from lessons order by group_id,source_index')
            for n,(gid,date,start,end,subject,full,teacher,room,sub,week,pair,repl) in enumerate(db.execute(query),1):
                group=groups_by_id[gid]
                date=dt.date.fromisoformat(date[:10]).isoformat()
                teacher=(full or teacher or '').strip()
                label = safe(teacher) if keep_teacher_names else (f'Преподаватель {teachers.setdefault(teacher, len(teachers)+1):04d}' if teacher else '')
                pack.write(line({'id':n,'group':group,'day':date,'date':date,'startsAt':start,'endsAt':end,
                    'subject':safe(subject),'teacher':label,'room':safe(room),
                    'participants':[{'group':group,'subgroup':int(sub) if sub and sub.isdecimal() else 0}],
                    'weekType':week if week is not None and SOURCE_WEEK.fullmatch(week) else None,
                    'pairNumber':int(pair) if pair and pair.isdecimal() else None,'isReplacement':repl=='true'}))
    return verify(output)

def verify(archive, target=None):
    if archive.stat().st_size > 50*1024*1024:
        raise ValueError('Archive size exceeds 50 MiB')
    with gzip.open(archive, 'rb') as packed:
        header = json.loads(packed.readline(1024*1024))
        fields = {'schema','source','snapshotDate','rowCount','firstDate','lastDate','groups','timeZone','teachersAnonymized'}
        if set(header)!=fields or header['schema']!=SCHEMA or header['timeZone']!='Europe/Moscow' or type(header['teachersAnonymized']) is not bool or header['source']!='https://edu.donstu.ru/':
            raise ValueError('Invalid archive header')
        groups = header['groups']
        if not 0 < header['rowCount'] <= LIMIT or not 0 < len(groups) <= 5000 or len(set(groups))!=len(groups) or any(not 0<len(g)<=150 or safe(g)!=g for g in groups):
            raise ValueError('Invalid groups or row count')
        group_set = set(groups)
        anonymous = header['teachersAnonymized']
        if target is not None:
            date = dt.date.fromisoformat(header['snapshotDate'])
            notice = f'Архив ДГТУ от {date:%d.%m.%Y}. Не обновляется автоматически.'
            if anonymous: notice += ' Преподаватели обезличены.'
            prefix = {'revision':1,'baseRevision':0,'timeZone':header['timeZone'],'groups':groups,'notice':notice}
            target.write(line(prefix).strip()[:-1]+b',"lessons":[')
        seen = collections.Counter()
        teacher_labels = set()
        rows_with_teacher = 0
        replacements = 0
        first, last = '9999-12-31','0001-01-01'
        count = 0
        while raw := packed.readline(16_384):
            count += 1
            if count > header['rowCount'] or not raw.endswith(b'\n'):
                raise ValueError('Unexpected row or oversized row')
            lesson = json.loads(raw)
            if set(lesson)!=LESSON_KEYS or lesson['id']!=count or lesson['group'] not in group_set:
                raise ValueError(f'Unexpected fields or group in row {count}')
            group, teacher = lesson['group'], lesson['teacher']
            persons = lesson['participants']
            if (not isinstance(persons,list) or len(persons)!=1 or set(persons[0])!={'group','subgroup'}
                or persons[0]['group']!=group or not isinstance(persons[0]['subgroup'],int) or persons[0]['subgroup']<0):
                raise ValueError(f'Invalid participants in row {count}')
            if (anonymous and teacher and not TEACHER_LABEL.fullmatch(teacher)) or any(len(lesson[k])>2000 or safe(lesson[k])!=lesson[k] for k in ('subject','room','teacher')):
                raise ValueError(f'Non-public detail in row {count}')
            day=dt.date.fromisoformat(lesson['date']).isoformat()
            if lesson['day']!=day or len(lesson['startsAt'])!=5 or len(lesson['endsAt'])!=5 or not dt.time.fromisoformat(lesson['startsAt'])<dt.time.fromisoformat(lesson['endsAt']):
                raise ValueError(f'Invalid date or time in row {count}')
            if (lesson['weekType'] is not None and not SOURCE_WEEK.fullmatch(lesson['weekType'])) or type(lesson['isReplacement']) is not bool or not (lesson['pairNumber'] is None or type(lesson['pairNumber']) is int):
                raise ValueError(f'Unexpected lesson detail in row {count}')
            first=min(first,day);last=max(last,day);seen[group]+=1
            if teacher:
                teacher_labels.add(teacher)
                rows_with_teacher += 1
            replacements += lesson['isReplacement']
            if target is not None:
                if count>1:target.write(b',')
                target.write(raw.rstrip(b'\n'))
        if count!=header['rowCount'] or first!=header['firstDate'] or last!=header['lastDate']:
            raise ValueError('Counts or dates differ from archive header')
        if target is not None:target.write(b']}')
    with archive.open('rb') as raw:
        sha=hashlib.file_digest(raw,'sha256').hexdigest()
    return {'rows':count,'groups':len(groups),'groupsWithLessons':len(seen),'firstDate':first,'lastDate':last,
            'bytes':archive.stat().st_size,'sha256':sha,'teachersAnonymized':anonymous,
            'teacherLabels':len(teacher_labels),'rowsWithTeacher':rows_with_teacher,'replacements':replacements}

def seed(archive, port, key):
    if not key or len(key)<32:
        raise ValueError('Set PUBLICATION_KEY for the test instance')
    if not 1<=port<=65535:
        raise ValueError('Invalid port')
    connection = http.client.HTTPConnection('127.0.0.1',port,timeout=360)
    try:
        connection.request('GET','/api/public/version')
        reply=connection.getresponse()
        if reply.status!=200 or json.loads(reply.read()).get('revision')!=0:
            raise ValueError('Refusing to overwrite an existing schedule')
        with tempfile.TemporaryFile() as body:
            result=verify(archive,body)
            length=body.tell();body.seek(0)
            connection.request('PUT','/api/internal/snapshot',body,headers={'Content-Type':'application/json',
                               'Content-Length':str(length),'X-Publish-Key':key})
            reply=connection.getresponse()
            if reply.status!=200 or json.loads(reply.read()).get('revision')!=1:
                raise ValueError(f'Publication did not succeed: HTTP {reply.status}')
        connection.request('GET','/api/public/search?kind=groups')
        reply=connection.getresponse()
        if reply.status!=200 or json.loads(reply.read()).get('total')!=result['rows']:
            raise ValueError('Published count does not match archive')
        return {**result,'revision':1}
    finally:
        connection.close()

CATALOG_FIELDS = {'groups':'name', 'teachers':'displayName', 'rooms':'label', 'subjects':'name'}
CATALOG_BATCHES = (('groups','rooms','teachers'), ('subjects',))


def catalog_rows(archive):
    """Use only public labels; never infer room features, capacities or teacher links."""
    values = {kind:set() for kind in CATALOG_FIELDS}
    with gzip.open(archive, 'rb') as packed:
        header = json.loads(packed.readline())
        values['groups'].update(header['groups'])
        for line in packed:
            lesson = json.loads(line)
            for field, kind in (('teacher','teachers'), ('room','rooms'), ('subject','subjects')):
                if kind != 'teachers' or not header['teachersAnonymized']:
                    value = lesson[field].strip()
                    if value:
                        values[kind].add(value)
    rows = {}
    excluded = {}
    for kind, field in CATALOG_FIELDS.items():
        valid = sorted(value for value in values[kind]
                       if 0 < len(value.encode('utf-16-le')) // 2 <= 150
                       and (kind != 'rooms' or any(ch.isalnum() for ch in value)))
        excluded[kind] = len(values[kind]) - len(valid)
        rows[kind] = {value:{'id':'archive:'+hashlib.sha256(value.encode()).hexdigest(),
                            field:value, 'snapshotDate':header['snapshotDate']} for value in valid}
    return rows, excluded, header['snapshotDate']


def seed_catalog(archive, host, port, password, login="dispatcher"):
    if host not in ('web','127.0.0.1') or not 1<=port<=65535 or not password:
        raise ValueError('Catalog seeding requires a local release gateway and release administrator credentials')
    verify(archive)
    rows, excluded, date = catalog_rows(archive)
    ns = 'dgtu-release-archive'
    token = None
    with closing(http.client.HTTPConnection(host, port, timeout=120)) as conn:
        def request(method, path, body=None, content='application/json'):
            headers = {'Content-Type':content}
            if token:
                headers['Authorization'] = 'Bearer '+token
            conn.request(method, path, body, headers)
            reply = conn.getresponse()
            data = reply.read()
            if reply.status != 200:
                raise ValueError(f'Catalog bootstrap: {path} returned HTTP {reply.status}')
            return json.loads(data)
        token = request('POST','/api/auth/login',line({'login':login,'password':password}))['token']
        total = 0
        for batch in CATALOG_BATCHES:
            current = request('GET','/api/catalog/snapshot')
            boundary = uuid.uuid4().hex
            parts = [f'--{boundary}\r\nContent-Disposition: form-data; name="namespace"\r\n\r\n{ns}\r\n'.encode()]
            expected = 0
            for kind in batch:
                existing = {row['name'] for row in current[kind]}
                new_items = [row for value,row in rows[kind].items() if value not in existing]
                if not new_items:
                    continue
                expected += len(new_items)
                parts.extend((
                    f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="{kind}.json"\r\nContent-Type: application/json\r\n\r\n'.encode(),
                    line({'schemaVersion':'0.1','datasetId':'dgtu-'+date,'entityType':kind,'items':new_items}),
                    b'\r\n'))
            if not expected:
                continue
            parts.append(f'--{boundary}--\r\n'.encode())
            preview = request('POST','/api/catalog/imports/preview',b''.join(parts),
                              'multipart/form-data; boundary='+boundary)
            if preview['created'] != expected or any(preview[k] for k in ('conflicts','updated','skipped','unchanged')):
                raise ValueError('Catalog import is not create-only; no changes were applied from this batch')
            result = request('POST','/api/catalog/imports/'+preview['id']+'/confirm')
            if result.get('applied') is not True:
                raise ValueError('Catalog import was not confirmed')
            total += expected
        after = request('GET','/api/catalog/snapshot')
        for kind in CATALOG_FIELDS:
            if not rows[kind].keys() <= {row['name'] for row in after[kind]}:
                raise ValueError(f'Catalog bootstrap failed to verify {kind}')
    return {'created':total, 'verified':{k:len(v) for k,v in rows.items()}, 'excluded':excluded}


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    sub=parser.add_subparsers(dest='operation',required=True)
    p=sub.add_parser('export');p.add_argument('source',type=Path);p.add_argument('output',type=Path)
    p.add_argument('--keep-teacher-names', action='store_true', help='Keep names visible in the group timetable; never copy contact or user fields')
    p=sub.add_parser('verify');p.add_argument('archive',type=Path,nargs='?',default=ARCHIVE)
    p=sub.add_parser('seed');p.add_argument('archive',type=Path,nargs='?',default=ARCHIVE)
    p.add_argument('--port',required=True,type=int);p.add_argument('--fresh-local',action='store_true',required=True)
    p=sub.add_parser('seed-catalog');p.add_argument('archive',type=Path)
    p.add_argument('--host',default='web');p.add_argument('--port',type=int,default=80)
    p.add_argument('--fresh-local',action='store_true',required=True)
    args=parser.parse_args()
    if args.operation=='export':result=export(args.source,args.output,args.keep_teacher_names)
    elif args.operation=='verify':result=verify(args.archive)
    elif args.operation=='seed-catalog':
        starter = os.getenv('RELEASE_STARTER_ACCOUNTS', '').lower() == 'true'
        login = 'admin' if starter else 'dispatcher'
        password = os.getenv('ADMIN_PASSWORD' if starter else 'DISPATCHER_PASSWORD')
        result = seed_catalog(args.archive, args.host, args.port, password, login)
    else:result=seed(args.archive,args.port,os.getenv('PUBLICATION_KEY'))
    print(json.dumps(result,ensure_ascii=False),flush=True)

if __name__=='__main__':
    main()
