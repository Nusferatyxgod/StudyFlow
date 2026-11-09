"""Независимая проверка сохранённого набора без сети и изменения файлов."""
import hashlib
import json
import sys
from collections import Counter
from datetime import date
from pathlib import Path


def verify(root):
    def read(name):
        return json.loads((root/name).read_text('utf-8'))
    manifest=read('manifest.json')
    report=read('collection-report.json')
    datasets={name:read(name+'.json') for name in ['sources','faculties','groups','teachers','subjects','rooms','lessons','calendar']}
    for name,value in datasets.items():
        assert value['datasetId']==manifest['datasetId'], name
        assert value['schemaVersion']=='0.1', name
        assert value['entityType']==name, name
        ids=[x['id'] for x in value['items']]
        assert len(ids)==len(set(ids)), f'Duplicate IDs: {name}'
    for f in manifest['files']:
        path=root/f['path']
        assert path.resolve().is_relative_to(root.resolve())
        assert hashlib.sha256(path.read_bytes()).hexdigest()==f['sha256'], f['path']
        if f['itemCount'] is not None:
            assert len(read(f['path'])['items'])==f['itemCount'], f['path']
    sources={s['id']:s for s in datasets['sources']['items']}
    parsed={}
    checked_refs=0
    for name,envelope in datasets.items():
        if name=='sources':continue
        for item in envelope['items']:
            assert item['sourceRefs'], (name,item['id'])
            for ref in item['sourceRefs']:
                source=sources[ref['sourceId']]
                if ref['pointer']:
                    if source['rawFile'] not in parsed:
                        parsed[source['rawFile']]=read(source['rawFile'])
                    value=parsed[source['rawFile']]
                    for segment in ref['pointer'][1:].split('/'):
                        segment=segment.replace('~1','/').replace('~0','~')
                        value=value[int(segment)] if isinstance(value,list) else value[segment]
                checked_refs+=1
    ids={name:{x['id'] for x in v['items']} for name,v in datasets.items()}
    groups={x['id']:x for x in datasets['groups']['items']}
    week_ids={w['id'] for c in datasets['calendar']['items'] for w in c['weekTypes']}
    for group in groups.values():
        assert group['facultyId'] is None or group['facultyId'] in ids['faculties']
    raw_count=0
    for source in sources.values():
        assert hashlib.sha256((root/source['rawFile']).read_bytes()).hexdigest()==source['sha256']
        if '/schedules/' in source['rawFile'] and '.attempt-' not in source['rawFile'] and source['httpStatus']==200:
            raw_count+=len(read(source['rawFile']).get('data',{}).get('rasp',[]))
    lessons=datasets['lessons']['items']
    assert raw_count==len(lessons),(raw_count,len(lessons))
    for lesson in lessons:
        for field,typ in [('subjectId','subjects'),('roomId','rooms')]:
            assert lesson[field] is None or lesson[field] in ids[typ],lesson['id']
        assert lesson['weekTypeId'] is None or lesson['weekTypeId'] in week_ids
        assert all(t in ids['teachers'] for t in lesson['teacherIds'] or [])
        assert lesson['participants']
        if lesson['date']:date.fromisoformat(lesson['date'])
        for participant in lesson['participants']:
            group=groups[participant['groupId']]
            assert participant['subgroupId'] is None or participant['subgroupId'] in {s['id'] for s in group['subgroups']}
    return {
        'datasetId':manifest['datasetId'],
        'completeForRequestedScope':report['completeForRequestedScope'],
        'counts':{k:len(v['items']) for k,v in datasets.items()},
        'countsByFaculty':report['countsByFaculty'],
        'rawRows':raw_count,'sourceRefsChecked':checked_refs,
        'filesChecked':len(manifest['files']),
        'emptyGroups':len(report['emptyGroupIds']),
        'subgroupsFromLabel':sum(p['subgroupFromLabel'] is not None for l in lessons for p in l['participants']),
        'effectiveSubgroups':sum(p['effectiveSubgroupNumber'] is not None for l in lessons for p in l['participants']),
        'lessonTypes':dict(Counter(l['lessonType']['code'] for l in lessons)),
        'issuesBySeverity':dict(Counter(i['severity'] for i in report['issues'])),
        'issuesByCode':dict(Counter(i['code'] for i in report['issues'])),
        'dateRange':manifest['observedDateRange']
    }


if __name__=='__main__':
    print(json.dumps(verify(Path(sys.argv[1])),ensure_ascii=False,indent=2))
