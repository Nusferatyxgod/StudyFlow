"""Integration contract for bulk workload, on the isolated Compose test project only."""
import concurrent.futures
import io
import json
import os
import subprocess
import urllib.error
import urllib.parse
import urllib.request
import uuid
import zipfile
from xml.sax.saxutils import escape

CATALOG = 'http://127.0.0.1:20001'
PLANNING = 'http://127.0.0.1:20002'
PUBLISHED = 'http://127.0.0.1:20003'
IDENTITY = 'http://127.0.0.1:20004'
PROJECT = 'sfbulkbackendqa'
PERIOD = ('2044-08-01', '2044-08-31')
CASE = uuid.uuid4().hex[:8]


def guarded_runtime():
    assert os.getenv('RUN_WORKLOAD_BULK_QA') == '1', 'Test writes only on a dedicated development stand.'
    for name, port in (('catalog', '20001'), ('planning','20002'), ('published','20003'), ('identity','20004')):
        result = subprocess.check_output(['docker','inspect','--format',
            '{{json .Config.Labels}}\n{{json .NetworkSettings.Ports}}', f'{PROJECT}-{name}-1'], text=True).splitlines()
        labels, ports = map(json.loads, result)
        assert labels['com.docker.compose.project'] == PROJECT
        assert ports['8080/tcp'] == [{'HostIp':'127.0.0.1','HostPort':port}]


def request(base, path, *, method='GET', data=None, token=None, mime='application/json'):
    headers = {'Content-Type':mime}
    if token:
        headers['Authorization'] = 'Bearer ' + token
    body = data if isinstance(data, bytes) else json.dumps(data).encode() if data is not None else None
    req = urllib.request.Request(base+path, data=body, method=method, headers=headers)
    try:
        with urllib.request.urlopen(req, timeout=40) as r:
            return r.status, json.load(r)
    except urllib.error.HTTPError as e:
        content = e.read()
        return e.code, json.loads(content) if content and e.headers.get_content_type()=='application/json' else None


def auth(login, password):
    status, user = request(IDENTITY,'/api/auth/login',method='POST',data=dict(login=login,password=password))
    assert status==200,status
    return user['token']


def form(file, filename, token, expected, preview_token=None, from_to=PERIOD):
    boundary = 'TestBulk'+uuid.uuid4().hex
    fields = {'from':from_to[0], 'to':from_to[1]}
    if preview_token is not None:
        fields['previewToken'] = preview_token
    data = bytearray()
    for key,value in fields.items():
        data.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n'.encode())
    data.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="{filename}"\r\n'
                'Content-Type: application/octet-stream\r\n\r\n'.encode())
    data.extend(file)
    data.extend(f'\r\n--{boundary}--\r\n'.encode())
    path = '/api/planning/workload/bulk/' + ('apply' if preview_token is not None else 'preview')
    status, result = request(PLANNING,path,method='POST',data=bytes(data),token=token,mime=f'multipart/form-data; boundary={boundary}')
    assert status == expected, (status, expected, result)
    return result


def jsonfile(rows, requirements=None):
    return json.dumps({'rows':rows, **({'requirements':requirements} if requirements is not None else {})}, ensure_ascii=False).encode()


def excel(sheets):
    main = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
    rel = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
    pk = 'http://schemas.openxmlformats.org/package/2006/relationships'
    def sheet(rows):
        return f'<worksheet xmlns="{main}"><sheetData>' + ''.join(
            f'<row r="{rn}">' + ''.join(
                f'<c r="{chr(65+ci)}{rn}"><v>{v}</v></c>' if isinstance(v,int) else
                f'<c r="{chr(65+ci)}{rn}" t="inlineStr"><is><t>{escape(v)}</t></is></c>'
                for ci,v in enumerate(row)) + '</row>' for rn,row in enumerate(rows,1)) + '</sheetData></worksheet>'
    data = io.BytesIO()
    with zipfile.ZipFile(data,'w',zipfile.ZIP_DEFLATED) as z:
        z.writestr('xl/workbook.xml', f'<workbook xmlns="{main}" xmlns:r="{rel}"><sheets>' + ''.join(
            f'<sheet name="{name}" sheetId="{i}" r:id="rId{i}"/>' for i,name in enumerate(sheets,1)) + '</sheets></workbook>')
        z.writestr('xl/_rels/workbook.xml.rels', f'<Relationships xmlns="{pk}">' + ''.join(
            f'<Relationship Id="rId{i}" Type="{rel}/worksheet" Target="worksheets/sheet{i}.xml"/>' for i in range(1,len(sheets)+1)) + '</Relationships>')
        for i, rows in enumerate(sheets.values(),1):
            z.writestr(f'xl/worksheets/sheet{i}.xml',sheet(rows))
    return data.getvalue()


def run():
    guarded_runtime()
    dispatcher = os.environ['DISPATCHER_PASSWORD']
    user = auth('dispatcher',dispatcher)
    alternate = auth('dispatcher',dispatcher)
    student = auth('student',os.environ['STUDENT_PASSWORD'])
    debug_suffix = f'Проверка {CASE}'
    group = f'УЧ-{CASE}'
    subject = f'Дисциплина {CASE}'
    teacher = f'Преподаватель {CASE}'
    projector = f'Проектор {CASE}'
    pc = f'Компьютеры {CASE}'
    def create(kind, data):
        status, result = request(CATALOG,'/api/catalog/'+kind,method='POST',data=data,token=user)
        assert status==201,(kind,status,result)
        return result['id']
    group_id = create('groups',{'name':group,'studentCount':20})
    subject_id = create('subjects',{'name':subject})
    teacher_id = create('teachers',{'name':teacher,'subjectIds':[subject_id]})
    ep = create('equipment',{'name':projector})
    ec = create('equipment',{'name':pc})
    workload = lambda: request(PLANNING,'/api/planning/workload',token=user)[1]
    revision = lambda: request(PUBLISHED,'/api/public/version')[1]['revision']
    before = len(workload())
    rev_before = revision()
    row = dict(group=group, subject=subject, kind='Лекция', academicHours=2, teacher=teacher, equipment=[projector], subgroup=1)
    rule = dict(subject=subject,kind='Лекция',equipment=[pc])
    payload = jsonfile([row],[rule])

    form(payload,'load.json',None,401)
    form(payload,'load.json',student,403)
    form(payload,'load.json',user,400,from_to=('2044-08-31','2044-08-01'))
    form(payload,'load.csv',user,400)
    invalid = form(jsonfile([row,{**row,'academicHours':3,'teacher':debug_suffix},{**row,'group':debug_suffix}]),'load.json',user,200)
    assert invalid['validCount']==1 and invalid['errorCount']==2 and invalid['previewToken'] is None
    assert any('чётное' in s for s in invalid['items'][1]['errors'])
    assert len(workload())==before
    duplicate= form(jsonfile([row,{**row,'kind':'  лекция  '}]),'load.json',user,200)
    assert duplicate['errorCount']==2 and all(any('повторяется' in e for e in i['errors']) for i in duplicate['items'])
    preview = form(payload,'load.json',user,200)
    assert preview['validCount']==1 and preview['totalPairs']==1 and preview['items'][0]['subgroup']==1
    assert set(preview['items'][0]['equipment']) == {projector,pc}
    assert len(workload())==before
    form(payload,'load.json',alternate,409,preview['previewToken'])
    form(jsonfile([{**row,'academicHours':4}],[rule]),'load.json',user,409,preview['previewToken'])
    changed_period = ('2044-09-01','2044-09-30')
    form(payload,'load.json',user,409,preview['previewToken'],changed_period)

    # Same label moves to a different catalog ID: valid new mapping requires a new preview.
    status,_ = request(CATALOG,f'/api/catalog/groups/{group_id}',method='PUT',
        data=dict(name=group+' старая',studentCount=20),token=user)
    assert status==200,status
    replacement = create('groups',{'name':group,'studentCount':20})
    assert replacement!=group_id
    form(payload,'load.json',user,409,preview['previewToken'])
    assert len(workload())==before
    preview = form(payload,'load.json',user,200)
    with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
        def attempt(index):
            try:
                return form(payload,'load.json',user,200,preview['previewToken'])
            except AssertionError as e:
                assert e.args[0][0]==409,e.args[0]
                return None
        responses = list(pool.map(attempt,range(2)))
    saved, = [r for r in responses if r is not None]
    assert saved['createdCount']==1 and saved['totalPairs']==1
    data = next(r['input'] for r in workload() if r['id']==saved['ids'][0])
    assert data['durationMinutes']==90 and data['participants']==[{'groupId':replacement,'subgroup':1}]
    assert sorted(data['equipmentIds'])==sorted([ep,ec])
    assert form(payload,'load.json',user,200)['errorCount']==1
    form(payload,'load.json',user,409,preview['previewToken'])

    wb = excel({'Нагрузка':[
        ['Группа','Дисциплина','Вид занятия','Учебные часы','Преподаватель','Оборудование','Подгруппа'],
        [group,subject,'Практика',4,teacher,projector,0],
        [group,subject,'Лабораторная',6,teacher,projector+'; '+pc,2]],
        'Требования':[['Дисциплина','Вид занятия','Оборудование'],[subject,'Практика',pc]]})
    x = form(wb,'load.xlsx',user,200)
    assert x['validCount']==2 and x['totalPairs']==5 and [i['row'] for i in x['items']]==[2,3]
    assert all(set(i['equipment'])=={projector,pc} for i in x['items'])
    assert form(wb,'load.xlsx',user,200)['previewToken']==x['previewToken']
    form(wb,'load.xlsx',user,200,x['previewToken'])
    assert len(workload())==before+3 and revision()==rev_before
    create('teachers',{'name':teacher})
    ambiguous = form(jsonfile([{**row,'kind':'Другой вид'}]),'load.json',user,200)
    assert ambiguous['errorCount']==1 and any('несколько совпадений' in e for e in ambiguous['items'][0]['errors'])
    print('PASS: JSON, XLSX, requirements union, real mappings, integer hours, auth, no preview writes, stale/changed-file checks, concurrent replay, persisted dedup, 90-minute defaults, no publication')


if __name__ == '__main__':
    run()
