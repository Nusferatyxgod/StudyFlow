"""Подготовка стенда на публичном SQLite-снимке ДГТУ и проверка результата SolverOracle."""

import argparse
from collections import Counter, defaultdict
from datetime import date, timedelta
from itertools import chain
import json
from pathlib import Path
import re

from compact_dgtu_snapshot import source_database


def prepare(args):
    if args.start > args.end:
        raise ValueError('Начальная дата позже конечной.')
    with source_database(args.snapshot) as database:
        groups = dict(database.execute('SELECT id,name_source FROM groups WHERE faculty_id=?', (args.faculty,)))
        selected = {key for key, name in groups.items() if re.fullmatch(args.groups, name or '')}
        rows = database.execute("""
            SELECT group_id,substr(date_source,1,10),starts_at_source,ends_at_source,
                subject_source,teacher_id_source,room_source,subgroup_source,replacement_source
            FROM lessons WHERE date_source >= ? AND date_source < ?
            ORDER BY group_id,source_index
        """, (args.start.isoformat(), (args.end + timedelta(days=1)).isoformat())).fetchall()
    sessions = defaultdict(set)
    fixed_only = set()
    selected_rows = 0
    for group, day, start, end, subject, teacher, room, subgroup, replacement in rows:
        selected_rows += group in selected
        if not all((day, start, end)) or start >= end:
            raise ValueError('В срезе есть запись с некорректным временем.')
        room = (room or '').strip()
        teacher = int(teacher or 0)
        # Для гипотезы об общей паре нужны оба идентификатора и точное совпадение полей.
        signature = (day, start, end, (subject or '').strip(), teacher, room)
        event = signature if teacher > 0 and room else (*signature, group)
        sessions[event].add((group, int(subgroup or 0)))
        if replacement != 'false':
            fixed_only.add(event)

    cases = defaultdict(list)
    fixed = []
    for event, participants in sessions.items():
        day, start, end, subject, teacher, room, *_ = event
        if event not in fixed_only and subject and teacher > 0 and room and all(group in selected for group, _ in participants):
            duration = minutes(end) - minutes(start)
            cases[(subject, teacher, tuple(sorted(participants)), duration)].append((day, start, end, room))
        else:
            fixed.append((day, start, end, teacher, room, participants))
    demand = sum(map(len, cases.values()))
    if not 0 < len(cases) <= 1000 or not 0 < demand <= 10000:
        raise ValueError(f'Срез вне пределов фонового API: {len(cases)} нагрузок и {demand} пар.')

    subjects = {subject: i for i, subject in enumerate(sorted({key[0] for key in cases}), 1)}
    rooms = {room: i for i, room in enumerate(sorted({entry[3] for items in cases.values() for entry in items}), 1)}
    teachers = defaultdict(set)
    workloads = []
    original = []
    for workload_id, ((subject, teacher, participants, duration), events) in enumerate(sorted(cases.items()), 1):
        teachers[teacher].add(subjects[subject])
        participant_list = [{'groupId': group, 'subgroup': subgroup} for group, subgroup in participants]
        workloads.append({'id': workload_id, 'version': 1, 'input': {
            'kind': subject.partition(' ')[0], 'subjectId': subjects[subject], 'participants': participant_list,
            'teacherIds': [teacher], 'from': args.start.isoformat(), 'to': args.end.isoformat(),
            'lessonCount': len(events), 'durationMinutes': duration, 'equipmentIds': [],
        }})
        if args.weekly_targets:
            counts = Counter(week_start(event[0]) for event in events)
            workloads[-1]['input']['weekTargets'] = [
                {'weekStart': week, 'lessonCount': count} for week, count in sorted(counts.items())
            ]
        original.extend({'workloadId': workload_id, 'number': i, 'date': day, 'startsAt': start,
                         'endsAt': end, 'roomId': rooms[room], 'teacherId': teacher, 'participants': participant_list}
                        for i, (day, start, end, room) in enumerate(sorted(events), 1))

    # Сохраняем всю известную занятость, относящуюся к ресурсам этого расчёта.
    target_groups = {p['groupId'] for event in original for p in event['participants']}
    occupied = []
    for day, start, end, teacher, room, participants in fixed:
        group_keys = [{'keys': [f'groups:id:{group}'], 'subgroup': subgroup}
                      for group, subgroup in sorted(participants) if group in target_groups]
        teacher_keys = [f'teachers:id:{teacher}'] if teacher in teachers else []
        room_keys = [f'rooms:id:{rooms[room]}'] if room in rooms else []
        if group_keys or teacher_keys or room_keys:
            occupied.append({'area': 'Снимок ДГТУ', 'id': len(occupied) + 1, 'date': day, 'startsAt': start,
                             'endsAt': end, 'groups': group_keys, 'teachers': teacher_keys, 'rooms': room_keys})

    slots = sorted({(day, start, end) for _, day, start, end, *_ in rows})
    start, end = args.start.isoformat(), args.end.isoformat()
    original.sort(key=lambda event: (event['workloadId'], event['number']))
    input_data = {
        'request': {'calendarId': 1, 'workloadIds': [item['id'] for item in workloads],
                    'allowUnverifiedCapacity': True, 'minimizeGroupGaps': args.minimize_gaps,
                    'spreadAcrossDays': args.spread_workload, 'spreadGroupDays': args.spread_group_days},
        'calendar': {'id': 1, 'version': 1, 'input': {'name': 'Срез ДГТУ', 'from': start, 'to': end,
            'slots': [{'weekday': weekday, 'startsAt': s, 'endsAt': e}
                      for weekday, s, e in sorted({(date.fromisoformat(day).isoweekday(), start, end)
                                                  for day, start, end in slots})], 'excludedDates': []}},
        'data': {'groups': [catalog(i, groups[i]) for i in sorted(target_groups)],
                 'teachers': [catalog(i, str(i), subject_ids=sorted(ids)) for i, ids in sorted(teachers.items())],
                 'rooms': [catalog(i, name) for name, i in rooms.items()],
                 'subjects': [catalog(i, name) for name, i in subjects.items()], 'equipment': []},
        'workloads': workloads, 'assigned': {}, 'assignedDays': [], 'weeks': [],
        'slots': [{'date': d, 'start': s, 'end': e} for d, s, e in slots], 'occupied': occupied, 'blocks': [],
    }
    stats = {'weeklyTargets': args.weekly_targets, 'from': start, 'to': end, 'facultyId': args.faculty, 'groupPattern': args.groups,
             'windowRows': len(rows), 'selectedRows': selected_rows, 'targetRows': sum(len(x['participants']) for x in original),
             'fixedEvents': len(fixed), 'relevantFixedEvents': len(occupied), 'groups': len(target_groups),
             'teachers': len(teachers), 'rooms': len(rooms), 'slots': len(slots), 'workloads': len(workloads),
             'pairs': demand, 'academicHours': demand * 2,
             'sharedPairs': sum(len({p['groupId'] for p in event['participants']}) > 1 for event in original)}
    write(args.input, input_data)
    write(args.baseline, {'stats': stats, 'original': original})
    print(json.dumps(stats, ensure_ascii=False))


def week_start(value):
    day = date.fromisoformat(value)
    return (day - timedelta(days=day.weekday())).isoformat()


def minutes(value):
    hour, minute = map(int, value[:5].split(':'))
    return 60 * hour + minute


def catalog(key, name, subject_ids=()):
    return {'id': key, 'name': name, 'equipmentIds': [], 'subjectIds': list(subject_ids), 'equipmentKnown': False}


def write(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, separators=(',', ':')), encoding='utf-8')


def read(path):
    return json.loads(path.read_text(encoding='utf-8'))


def resources(event):
    if 'groups' in event:
        groups = [(key, p['subgroup']) for p in event['groups'] for key in p['keys']]
        return groups + [(key, 0) for key in event['teachers'] + event['rooms']]
    return [(f'groups:id:{p["groupId"]}', p['subgroup']) for p in event['participants']] + [
        (f'teachers:id:{event["teacherId"]}', 0), (f'rooms:id:{event["roomId"]}', 0)]


def conflicts(events, fixed):
    by_key = defaultdict(list)
    for event in fixed:
        for key, subgroup in set(resources(event)):
            by_key[event['date'], key].append((minutes(event['startsAt']), minutes(event['endsAt']), subgroup, True))
    counts = Counter()
    for event in events:
        start, end = minutes(event['startsAt']), minutes(event['endsAt'])
        for key, subgroup in set(resources(event)):
            for other_start, other_end, other_subgroup, external in by_key[event['date'], key]:
                if start < other_end and other_start < end and (not subgroup or not other_subgroup or subgroup == other_subgroup):
                    counts[('external' if external else 'internal') + ':' + key.split(':')[0]] += 1
            by_key[event['date'], key].append((start, end, subgroup, False))
    return dict(sorted(counts.items()))


def distribution(events):
    workload_days = Counter((event['workloadId'], event['date']) for event in events)
    group_days = Counter((group, event['date']) for event in events
                         for group in {p['groupId'] for p in event['participants']})
    return {'pairsByMonth': dict(sorted(Counter(event['date'][:7] for event in events).items())),
            'repeatPairsOnSameDay': sum(count - 1 for count in workload_days.values()),
            'groupDays': len(group_days), 'singlePairGroupDays': sum(count == 1 for count in group_days.values())}


def group_windows(data, original, placed):
    calendar = defaultdict(list)
    for slot in data['slots']:
        calendar[slot['date']].append((minutes(slot['start']), minutes(slot['end'])))
    for slots in calendar.values():
        slots.sort()
    selected = [w['input']['participants'] for w in data['workloads']]
    subgroups = {p['groupId']: set() for p in chain.from_iterable(selected)}

    def participants(event):
        if 'groups' not in event:
            return [(p['groupId'], p['subgroup']) for p in event['participants']]
        return [(int(key.split(':')[-1]), group['subgroup']) for group in event['groups']
                for key in group['keys'] if key.startswith('groups:id:')]

    fixed = [(event, participants(event)) for event in data['occupied'] if event['groups']]
    planned_members = ((p['groupId'], p['subgroup']) for p in chain.from_iterable(selected))
    fixed_members = chain.from_iterable(members for _, members in fixed)
    for group, subgroup in chain(planned_members, fixed_members):
        if group in subgroups and subgroup > 0:
            subgroups[group].add(subgroup)

    def fill(busy, rows):
        for event, members in rows:
            day, start, end = event['date'], minutes(event['startsAt']), minutes(event['endsAt'])
            overlaps = {i for i, (left, right) in enumerate(calendar[day]) if start < right and left < end}
            if not overlaps:
                continue
            for group, subgroup in members:
                if group in subgroups:
                    for track in ([subgroup] if subgroup else subgroups[group] or [0]):
                        busy[group, track, day].update(overlaps)

    def compare(events):
        busy = defaultdict(set, {key: set(indices) for key, indices in existing.items()})
        fill(busy, ((event, participants(event)) for event in events))
        return count(busy)

    def count(busy):
        return sum(max(indices) - min(indices) + 1 - len(indices) for indices in busy.values())

    existing = defaultdict(set)
    fill(existing, fixed)
    return {'externalOnly': count(existing), 'originalWithExternal': compare(original), 'resultWithExternal': compare(placed)}


def verify(args):
    data, baseline, outcome = read(args.input), read(args.baseline), read(args.result)
    result = outcome['calculation']
    placed, unplaced = result['placed'], result['unplaced']
    schedule = defaultdict(list)
    slots = {(s['date'], minutes(s['start']), minutes(s['end'])) for s in data['slots']}
    rooms = {r['id'] for r in data['data']['rooms']}
    workloads = {w['id']: w['input'] for w in data['workloads']}
    for lesson in placed:
        workload = workloads[lesson['workloadId']]
        start, end = minutes(lesson['startsAt']), minutes(lesson['endsAt'])
        if (lesson['participants'] != workload['participants'] or lesson['subjectId'] != workload['subjectId']
                or lesson['kind'] != workload['kind'] or lesson['teacherId'] not in workload['teacherIds']
                or lesson['roomId'] not in rooms or lesson['equipmentIds'] != [] or not lesson['capacityUnchecked']
                or end - start != workload['durationMinutes'] or (lesson['date'], start, end) not in slots):
            raise ValueError(f'Пара нарушает условия стенда: {lesson}')
        schedule[lesson['workloadId']].append(lesson['number'])
    missing = {w['workloadId']: w['count'] for w in unplaced}
    expected_weeks = {(key, week['weekStart']): week['lessonCount']
                      for key, workload in workloads.items() for week in workload.get('weekTargets', [])}
    actual_weeks = Counter((lesson['workloadId'], week_start(lesson['date'])) for lesson in placed
                           if workloads[lesson['workloadId']].get('weekTargets'))
    missed_weeks = {(item['workloadId'], week['weekStart']): week['count']
                    for item in unplaced for week in (item.get('weeks') or [])}
    if actual_weeks + Counter(missed_weeks) != Counter(expected_weeks):
        raise ValueError('Нарушено сохранение нагрузки конкретных недель или неверен отчёт остатка.')
    coverage = result.get('weekCoverage')
    if coverage is not None:
        counts = {(item['workloadId'], week['weekStart']): (week['planned'], week['assigned'], week['placed'])
                  for item in coverage for week in item['weeks']}
        assigned = {(item['workloadId'], item['week']): item['count'] for item in data['weeks']}
        expected_coverage = {key: (total, assigned.get(key, 0), actual_weeks[key]) for key, total in expected_weeks.items()}
        if counts != expected_coverage or sum(len(item['weeks']) for item in coverage) != len(counts):
            raise ValueError('Недельная сводка не соответствует плану и фактической расстановке.')
    if len(missing) != len(unplaced) or missing.keys() - workloads.keys() or any(n <= 0 for n in missing.values()):
        raise ValueError('Некорректный список неразмещённых занятий.')
    for key, workload in workloads.items():
        numbers = schedule[key]
        if sorted(numbers) != list(range(1, len(numbers) + 1)) or len(numbers) + missing.get(key, 0) != workload['lessonCount']:
            raise ValueError(f'Нарушено сохранение нагрузки {key}.')
    actual_conflicts = conflicts(placed, data['occupied'])
    if actual_conflicts:
        raise ValueError(f'Выявлены пересечения в результате: {actual_conflicts}')
    windows = group_windows(data, baseline['original'], placed)
    result_distribution = distribution(placed)
    quality = result.get('quality')
    if quality is not None and quality != {'groupWindows': windows['resultWithExternal'],
                                           'singlePairGroupDays': result_distribution['singlePairGroupDays']}:
        raise ValueError('Показатели качества не соответствуют предложенным и существующим парам.')
    summary = baseline['stats'] | {key: outcome[key] for key in ('budgetSeconds', 'elapsedMs', 'peakWorkingSetMiB')}
    summary |= {'method': result['searchMethod'], 'limitReached': result['searchReport']['limitReached'],
                'partitionReport': result.get('partitionReport'), 'placed': len(placed), 'unplaced': sum(missing.values()),
                'baselineOverlaps': conflicts(baseline['original'], data['occupied']), 'resultOverlaps': actual_conflicts,
                'baselineDistribution': distribution(baseline['original']), 'resultDistribution': result_distribution,
                'groupWindows': windows, 'qualityVerified': quality is not None,
                'workloadWeeks': len(expected_weeks), 'unfilledWorkloadWeeks': len(missed_weeks),
                'weekCoverageVerified': coverage is not None}
    print(json.dumps(summary, ensure_ascii=False))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest='mode', required=True)
    build = commands.add_parser('prepare')
    build.add_argument('--snapshot', type=Path, required=True)
    build.add_argument('--faculty', type=int, required=True)
    build.add_argument('--groups', required=True, help='Регулярное выражение для полного имени группы.')
    build.add_argument('--start', type=date.fromisoformat, required=True)
    build.add_argument('--end', type=date.fromisoformat, required=True)
    build.add_argument('--weekly-targets', action='store_true', help='Взять недельный объём из снимка.')
    build.add_argument('--minimize-gaps', action='store_true')
    build.add_argument('--spread-workload', action='store_true')
    build.add_argument('--spread-group-days', action='store_true')
    check = commands.add_parser('verify')
    check.add_argument('--result', type=Path, required=True)
    for command in (build, check):
        command.add_argument('--input', type=Path, required=True)
        command.add_argument('--baseline', type=Path, required=True)
    args = parser.parse_args()
    (prepare if args.mode == 'prepare' else verify)(args)


if __name__ == '__main__':
    main()
