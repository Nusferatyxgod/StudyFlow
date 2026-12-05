"""Build Phase 2 room completion from reviewed Phase 1 and the pinned DGTU archive."""
import argparse
from collections import Counter, defaultdict
import gzip
import json
from pathlib import Path
import re

from dgtu_archive_enrichment import (ARCHIVE, ARCHIVE_HASH, COMPUTING, digest, learning_kind, normalize)
from dgtu_room_completion import TYPE_DEFAULT_CAPACITY

# Generic equipment categories for planner use, never models, quantities or verified inventory.
SPECIALTIES = (
    ('chemistry','Химическое оборудование',r'хими[яией]|химичес|биохими|аналитическ[а-я]*\s+хими'),
    ('biology','Биологическое лабораторное оборудование',r'биологи|микробиолог|биотехнолог|генетик|ботаник|зоологи|анатоми|физиологи'),
    ('electronics','Электротехническое и электронное оборудование',r'электроник|электротех|электрическ[а-я]*\s+(?:цеп|машин)|схемотех|радиотех|микропроцессор|микроэлектрон|силов[а-я]*\s+электрон|систем[а-я]*\s+автоматик'),
    ('physics','Физическое лабораторное оборудование',r'физик|оптик|термодинамик|квантов|электромагнет|акустик'),
    ('materials','Оборудование для испытаний материалов',r'материаловед|прочност|сопротивлен[а-я]*\s+материал|испытан[а-я]*\s+материал|металлограф|металловеден'),
    ('manufacturing','Машиностроительное оборудование',r'машиностро|станк|обработк[а-я]*\s+металл|сварк|сварочн|металлореж|технологи[а-я]*\s+машин|мехатрон'),
    ('surveying','Геодезическое оборудование',r'геодези|топограф'),
    ('construction','Лабораторное оборудование для строительства',r'строительн[а-я]*\s+(?:материал|механик|конструкц)|бетон|грунт|сантех'),
    ('food','Оборудование для пищевых технологий',r'пищев|продукт[а-я]*\s+питан|технологи[а-я]*\s+(?:молок|мяс|хлеб|кондитер)'),
    ('agriculture','Агротехническое оборудование',r'агротех|агроном|растениевод|животновод|ветеринар|почвовед'),
    ('drawing','Чертёжное оснащение',r'черчен|начертательн|инженерн[а-я]*\s+график|техническ[а-я]*\s+рисунк'),
    ('measurement','Измерительное лабораторное оборудование',r'метрологи|измерени[еяй]|измерительн|контрол[а-я]*\s+качеств'),
    ('sport','Спортивный инвентарь',r'физическ[а-я]*\s+культур|физическ[а-я]*\s+воспитан|спортивн[а-я]*\s+подготовк'),
)
MATCHERS = [(key, name, re.compile(pattern)) for key,name,pattern in SPECIALTIES]
LABELS = {key:name for key,name,_ in SPECIALTIES} | {'it':'пк'}
LAB_SPECIALTIES = frozenset(key for key in LABELS if key not in ('sport','drawing','it'))
FIELDS=('capacity','roomType','equipmentKnown','equipmentIds')


def specialty(subject, kind):
    if kind=='sport': return 'sport'
    if kind not in ('laboratory','practical'): return None
    # Prefer the discipline itself over a generic use of a computer in its title.
    for key,_,pattern in MATCHERS:
        if pattern.search(subject): return key
    return 'it' if COMPUTING.search(subject) else None


def evidence(archive, room_labels):
    if digest(archive)!=ARCHIVE_HASH: raise ValueError('Ожидался проверенный ноябрьский архив ДГТУ.')
    rooms=defaultdict(dict)
    with gzip.open(archive, 'rt', encoding='utf-8') as stream:
        header=json.loads(next(stream))
        n=0
        for line in stream:
            n+=1
            r=json.loads(line); label=r['room'].strip()
            if label not in room_labels:continue
            subject=normalize(r['subject']); kind=learning_kind(subject)
            spec=specialty(subject,kind)
            if spec:
                # Co-taught cohorts should not duplicate the same lesson.
                rooms[label][r['date'],r['startsAt'],r['endsAt'],subject,r['teacher'].strip()]=(spec,kind)
    if n!=header['rowCount']:raise ValueError('Число строк архива изменилось.')
    result={}
    for label,episodes in rooms.items():
        days=defaultdict(set); labs=defaultdict(set); amounts=Counter()
        for (day,*_),(spec,kind) in episodes.items():
            days[spec].add(day); amounts[spec]+=1
            if kind=='laboratory':labs[spec].add(day)
        rated={}
        for spec in sorted(days):
            # IT: existing rule; sports: direct schedule evidence. For material lab categories
            # require actual lab repeats, or repeated practice occupying most specialist work.
            n_days,n_labs=len(days[spec]),len(labs[spec])
            qualified=(n_labs>=3 or (n_days>=5 and amounts[spec]*2>=sum(amounts.values())))
            if spec in ('it','sport','drawing'): qualified=n_days>=3
            if qualified:rated[spec]={'days':n_days,'labDays':n_labs,'distinctMeetings':amounts[spec]}
        if rated:result[label]=rated
    return result


def plan(phase1, observed):
    counters=Counter(); changes=[]; all_rooms=[]
    for row in phase1['allRooms']:
        original=row['before']
        expected={k:row['after'][k] for k in FIELDS}
        updated=dict(expected)
        label=row['name']
        e=observed.get(label,{}) if row['decision']!='not_exactly_bound_or_ambiguous' else {}
        sources={}
        manual_type=original['roomType'] is not None
        manual_capacity=original['capacity'] is not None
        manual_equipment=original['equipmentKnown'] is True
        ranked=sorted(e, key=lambda x:(-e[x]['labDays'],-e[x]['days'],-e[x]['distinctMeetings'],x))
        main_lab=next((x for x in ranked if x in LAB_SPECIALTIES),None)
        if not manual_type:
            if main_lab and (updated['roomType']!='Лекционная' or e[main_lab]['labDays']>=3):
                updated['roomType']='Лаборатория'
                sources['roomType']='архив: профильная лабораторная или повторная специальная практика'
            elif updated['roomType'] is None:
                updated['roomType']='Универсальная'
                sources['roomType']='рабочая общая категория: архив не определяет специализацию'
        if not manual_capacity:
            cap=TYPE_DEFAULT_CAPACITY.get(updated['roomType'],35)
            if updated['capacity']!=cap:
                updated['capacity']=cap
                sources['capacity']='рабочая норма 110 для поточной лекционной, 35 для остальных'
        names=[]
        if not manual_equipment:
            names=[LABELS[k] for k in sorted(e) if k!='it']
            if 'it' in e and 3 not in (updated['equipmentIds'] or []):
                updated['equipmentIds']=sorted(set(updated['equipmentIds'] or []) | {3})
                sources['equipment']='рабочее оснащение по повторяемым профильным занятиям в архиве'
            if names:
                sources['equipment']='рабочее оснащение по повторяемым профильным занятиям в архиве'
            if not names and not updated['equipmentIds']:
                names=['Базовое оснащение']
                sources['equipment']='универсальная рабочая метка: фактический состав не установлен'
            if not updated['equipmentKnown']:
                sources.setdefault('equipment','рабочая модель оснащения')
                updated['equipmentKnown']=True
            counters.update('equipment:'+n for n in names)
        description='; '.join(dict.fromkeys(sources.values())) or 'Ручные/ранее заполненные данные сохранены.'
        record={'id':row['id'],'name':label,'before':expected,'after':updated,
                'equipmentNamesToAdd':names,'reason':description,'sources':sources,
                'preservedManual':{'roomType':manual_type,'capacity':manual_capacity,'equipmentKnown':manual_equipment},
                'archiveEvidence':e}
        if updated!=expected or names:changes.append(record)
        all_rooms.append(record)
        counters['finalType:'+updated['roomType']]+=1
        counters['finalCapacity:'+str(updated['capacity'])]+=1
        counters['equipmentWorkingKnown']+=bool(updated['equipmentKnown'])
    return {'archiveSha256':ARCHIVE_HASH,'targetUrl':phase1['targetUrl'],'publicVersion':phase1['publicVersion'],
            'counts':{'rooms':len(all_rooms),'changed':len(changes),'details':dict(sorted(counters.items()))},
            'changes':changes,'allRooms':all_rooms}


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--archive',type=Path,default=ARCHIVE)
    parser.add_argument('--phase1',type=Path,required=True)
    parser.add_argument('--output',type=Path,required=True)
    args=parser.parse_args()
    base=json.loads(args.phase1.read_bytes())
    if base['archiveSha256']!=ARCHIVE_HASH:raise ValueError('План первой фазы привязан к другому архиву.')
    rooms={r['name'] for r in base['allRooms'] if r['decision']!='not_exactly_bound_or_ambiguous'}
    result=plan(base,evidence(args.archive,rooms))
    with args.output.open('x',encoding='utf-8') as stream:json.dump(result,stream,ensure_ascii=False,indent=2)
    print(json.dumps(result['counts'],ensure_ascii=False))

if __name__=='__main__':main()
