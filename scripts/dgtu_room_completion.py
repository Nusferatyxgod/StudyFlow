"""Read-only room planning for the pinned DGTU archive and a Catalog snapshot."""
import argparse
from collections import Counter, defaultdict
import gzip
import json
import os
from pathlib import Path

from dgtu_archive_enrichment import (ARCHIVE, ARCHIVE_HASH, CatalogApi, COMPUTING, MIN_DATES,
                                     OFFICIAL_ROOM_PROFILES, ROOM, SPORT_ROOM, digest, learning_kind,
                                     normalize, source_id)

TYPE_DEFAULT_CAPACITY = {'Лаборатория':35, 'Компьютерная':35, 'Лекционная':110}
TYPES = {'laboratory':'Лаборатория', 'lecture':'Лекционная'}
OTHER_TYPES = {'practical':'Практическая', 'mixed':'Смешанная', 'sport':'Спортивная'}
ROOM_FIELDS = ('capacity','roomType','equipmentIds','equipmentKnown')


def observe(archive):
    if digest(archive) != ARCHIVE_HASH:
        raise ValueError('Ожидался проверенный ноябрьский архив ДГТУ.')
    episodes = defaultdict(dict)
    with gzip.open(archive, 'rt', encoding='utf-8') as stream:
        header = json.loads(next(stream))
        n=0
        for line in stream:
            n+=1
            r=json.loads(line)
            room=r['room'].strip()
            if not room or not (ROOM.fullmatch(normalize(room)) or SPORT_ROOM.fullmatch(normalize(room))):
                continue
            subject=normalize(r['subject'])
            kind=learning_kind(subject)
            computer=kind in ('laboratory','practical') and bool(COMPUTING.search(subject))
            # Different group views of the same lesson do not increase weight.
            key=(r['date'], r['startsAt'], r['endsAt'], subject, r['teacher'].strip())
            episodes[room][key]=(kind, computer)
    if n != header['rowCount']:
        raise ValueError('Число строк архива изменилось.')
    return summarize(episodes)


def summarize(episodes):
    rooms={}
    for room, values in episodes.items():
        by_kind=Counter()
        kind_dates=defaultdict(set)
        computer_dates=set()
        for (day,*_), (kind,computer) in values.items():
            if kind:
                by_kind[kind]+=1
                kind_dates[kind].add(day)
            if computer:
                computer_dates.add(day)
        winner=[kind for kind,count in by_kind.items()
                if len(kind_dates[kind]) >= MIN_DATES and count*3 >= len(values)*2]
        rooms[room]={'lessonObservations':len(values), 'use':winner[0] if winner else
                     'mixed' if sum(len(d)>=MIN_DATES for d in kind_dates.values())>1 else 'unknown',
                     'computerDays':len(computer_dates), 'kindCounts':dict(sorted(by_kind.items()))}
    return rooms


def plan_rooms(archive, catalog):
    return make_plan(observe(archive),catalog)


def make_plan(evidence,catalog):
    names=Counter(normalize(r['name']) for r in catalog['rooms'])
    pc=[r for r in catalog['equipment'] if normalize(r['name'])=='пк']
    if not pc:
        pc=[r for r in catalog['equipment'] if normalize(r['name'])=='компьютеры']
    if len(pc)>1:
        raise ValueError('Найдены дубликаты оборудования ПК; выберите каноническую запись.')
    pc_id=pc[0]['id'] if pc else None
    room_rows=[]; changes=[]; counters=Counter()
    for room in sorted(catalog['rooms'],key=lambda r:r['id']):
        old={field:room.get(field) for field in ROOM_FIELDS}
        after=dict(old)
        record={'id':room['id'],'name':room['name'],'before':old,'after':after,'sources':{}}
        room_rows.append(record)
        name=room['name']
        e=evidence.get(name)
        official=name in OFFICIAL_ROOM_PROFILES
        if names[normalize(name)] != 1 or source_id(name) not in (room.get('sourceIds') or []):
            record['decision']='not_exactly_bound_or_ambiguous'
            counters[record['decision']]+=1
            continue
        record['evidence']=e
        computer=official or (e is not None and e['computerDays']>=MIN_DATES)
        usage=e['use'] if e else 'unknown'
        counters['use:'+usage]+=1
        if computer:
            counters['pcEligible']+=1
        if after['roomType'] is None:
            if usage in TYPES:
                after['roomType']=TYPES[usage]
                record['sources']['roomType']='archive_dominant_kind'
            elif computer and usage != 'sport':
                after['roomType']='Компьютерная'
                record['sources']['roomType']='official_pc' if official else 'archive_repeated_it_practicals'
            elif usage in OTHER_TYPES:
                after['roomType']=OTHER_TYPES[usage]
                record['sources']['roomType']='archive_observed_use_category'
        if after['capacity'] is None and after['roomType'] in TYPE_DEFAULT_CAPACITY:
            after['capacity']=TYPE_DEFAULT_CAPACITY[after['roomType']]
            record['sources']['capacity']='user_operating_default_not_physical_inventory'
        # Known inventory is authoritative even when it contains no computers.
        if computer and not old['equipmentKnown'] and pc_id is not None:
            after['equipmentIds']=sorted(set(old['equipmentIds'] or []) | {pc_id})
            after['equipmentKnown']=True
            record['sources']['equipmentKnown']='user_operating_rule_pc_not_verified_inventory'
            if after['equipmentIds']!=old['equipmentIds']:
                record['sources']['equipmentIds']='official_pc' if official else 'archive_repeated_it_practicals'
        record['decision']='planned' if after!=old else 'untouched'
        counters[record['decision']]+=1
        counters.update('updated:'+field for field in record['sources'])
        if after!=old:changes.append(record)
    counts={'allRooms':len(room_rows),'changes':len(changes),'pcEquipmentId':pc_id,
            'knownCapacityAfter':sum(r['after']['capacity'] is not None for r in room_rows),
            'knownTypeAfter':sum(r['after']['roomType'] is not None for r in room_rows),
            'details':dict(sorted(counters.items()))}
    return {'archiveSha256':ARCHIVE_HASH,'counts':counts,'changes':changes,'allRooms':room_rows}


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--archive',type=Path,default=ARCHIVE)
    parser.add_argument('--url',required=True)
    parser.add_argument('--output',type=Path,required=True)
    args=parser.parse_args()
    client=CatalogApi(args.url)
    client.token=client.request('POST','/api/auth/login',{'login':'dispatcher',
                                'password':os.environ['DISPATCHER_PASSWORD']})['token']
    before=client.request('GET','/api/public/version')
    result=plan_rooms(args.archive,client.request('GET','/api/catalog/snapshot'))
    if client.request('GET','/api/public/version')!=before:
        raise RuntimeError('Публикация изменилась во время предпросмотра.')
    result.update(targetUrl=client.base,publicVersion=before)
    with args.output.open('x',encoding='utf-8') as stream:json.dump(result,stream,ensure_ascii=False,indent=2)
    print(json.dumps(result['counts'],ensure_ascii=False))

if __name__=='__main__':main()
