"""Проверка последовательных расчётов по срезу ДГТУ на пустом тестовом стенде."""

import argparse
from collections import Counter
import json
import os
from pathlib import Path
import time
import urllib.error
import urllib.request

from dgtu_solver_check import conflicts, minutes, read, week_start, write


class StudyFlow:
    def __init__(self, base):
        self.base = base.rstrip('/')
        self.token = None

    def call(self, method, path, data=None, expected=200):
        headers = {'Content-Type': 'application/json'}
        if self.token:
            headers['Authorization'] = f'Bearer {self.token}'
        body = json.dumps(data).encode() if data is not None else None
        request = urllib.request.Request(self.base + path, body, headers, method=method)
        try:
            with urllib.request.urlopen(request, timeout=60) as response:
                status, body = response.status, response.read()
        except urllib.error.HTTPError as error:
            status, body = error.code, error.read()
        if status != expected:
            raise RuntimeError(f'{method} {path}: HTTP {status}, ожидался {expected}. {body[:1000].decode(errors="replace")}')
        return json.loads(body) if body else None

    def plan(self, kind, value):
        return self.call('POST', '/api/planning/' + kind, {'version': 0, 'input': value})

    def drafts(self):
        return {draft['id']: draft for draft in self.call('GET', '/api/planning/generated-drafts')}

    def calculate(self, calendar, workloads, seconds):
        started = time.monotonic()
        query = {'calendarId': calendar, 'workloadIds': list(workloads), 'spreadAcrossDays': True, 'preferEarlier': True}
        job_id = self.call('POST', '/api/planning/calculation-jobs',
                           {'calculation': query, 'solverSeconds': seconds}, 202)['id']
        path = f'/api/planning/calculation-jobs/{job_id}'
        print(f'Задача {job_id}: {len(workloads)} нагрузок.', flush=True)
        until = started + seconds + 90
        while time.monotonic() < until:
            state = self.call('GET', path)
            if state['status'] == 'completed':
                result = self.call('GET', path + '/result')
                return result, round(time.monotonic() - started, 2)
            if state['status'] in {'failed', 'paused'}:
                raise RuntimeError(f'Задача {job_id} завершилась в состоянии {state["status"]}: {state}')
            time.sleep(.5)
        raise TimeoutError(f'Задача {job_id} не завершилась за отведённое время.')

    def apply(self, result, expected=200):
        return self.call('POST', f'/api/planning/workload-calculation/{result["calculationId"]}/apply',
                         expected=expected)


def seed(api, data):
    def entry(kind, name, **fields):
        data = {'name': name[:150], **fields}
        return api.call('POST', '/api/catalog/' + kind, data, 201)['id']

    catalog = data['data']
    # Искусственные значения нужны для проверки пути сохранения. Идентификаторы и недельные объёмы взяты из среза.
    student_count = 20
    max_groups = max(len({p['groupId'] for p in row['input']['participants']}) for row in data['workloads'])
    capacity = student_count * max_groups
    equipment = entry('equipment', 'Тест ДГТУ · маркер аудиторий стенда')
    subjects = {item['id']: entry('subjects', f'Тест ДГТУ · {item["id"]} · {item["name"]}') for item in catalog['subjects']}
    teachers = {item['id']: entry('teachers', f'Тест ДГТУ · преподаватель {item["id"]}',
                                 subjectIds=[subjects[subject] for subject in item['subjectIds']])
                for item in catalog['teachers']}
    groups = {item['id']: entry('groups', f'Тест ДГТУ · {item["id"]} · {item["name"]}', studentCount=student_count)
              for item in catalog['groups']}
    rooms = {entry('rooms', f'Тест ДГТУ · {item["id"]} · {item["name"]}', capacity=capacity,
                   equipmentKnown=True, equipmentIds=[equipment]) for item in catalog['rooms']}
    calendar = api.plan('calendars', {**data['calendar']['input'], 'name': 'Тест ДГТУ · осенний календарь'})['id']
    print(f'Подготовлены справочники: {len(groups)} групп, {len(teachers)} преподавателей, {len(rooms)} аудиторий.', flush=True)
    workloads = {}
    for row in data['workloads']:
        value = row['input']
        saved = api.plan('workload', {**value, 'subjectId': subjects[value['subjectId']],
                                     'participants': [{**p, 'groupId': groups[p['groupId']]} for p in value['participants']],
                                     'teacherIds': [teachers[teacher] for teacher in value['teacherIds']],
                                     'equipmentIds': [equipment]})
        workloads[saved['id']] = saved['input']
    return calendar, workloads, rooms, {'studentsPerGroup': student_count, 'roomCapacity': capacity}


def verify(result, workloads, rooms, fixed=()):
    placed = result['placed']
    total = sum(workload['lessonCount'] for workload in workloads.values())
    assert len(placed) == total and not result['unplaced'], (len(placed), total, result['unplaced'][:5])
    for lesson in placed:
        workload = workloads[lesson['workloadId']]
        assert lesson['participants'] == workload['participants'] and lesson['teacherId'] in workload['teacherIds'], lesson
        assert lesson['roomId'] in rooms and not lesson['capacityUnchecked'], lesson
        assert minutes(lesson['endsAt']) - minutes(lesson['startsAt']) == workload['durationMinutes'], lesson
    expected_weeks = Counter({(key, week['weekStart']): week['lessonCount'] for key, workload in workloads.items()
                              for week in workload['weekTargets']})
    actual_weeks = Counter((lesson['workloadId'], week_start(lesson['date'])) for lesson in placed)
    assert actual_weeks == expected_weeks, (actual_weeks - expected_weeks, expected_weeks - actual_weeks)
    assert not conflicts(placed, fixed), 'В расчёте выявлены пересечения по общим ресурсам.'
    return len(expected_weeks)


def check(args):
    data = read(args.input)
    if len(data['workloads']) < 2 or any(not row['input'].get('weekTargets') for row in data['workloads']):
        raise ValueError('Нужны минимум две записи с недельным планом. Подготовьте срез с --weekly-targets.')
    api = StudyFlow(args.url)
    api.token = api.call('POST', '/api/auth/login',
                         {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})['token']
    if api.drafts() or any(api.call('GET', '/api/planning/' + kind) for kind in ('workload', 'calendars', 'lessons', 'imports')):
        raise ValueError('Для проверки требуется отдельный пустой тестовый стенд.')
    public = api.call('GET', '/api/public/version')
    calendar, workloads, rooms, dimensions = seed(api, data)
    items = list(workloads.items())
    first, second = dict(items[::2]), dict(items[1::2])

    initial, first_seconds = api.calculate(calendar, first, args.seconds)
    stale, stale_seconds = api.calculate(calendar, second, args.seconds)
    weeks = verify(initial, first, rooms) + verify(stale, second, rooms)
    overlaps = conflicts(stale['placed'], initial['placed'])
    assert all(overlaps.get('external:' + kind, 0) > 0 for kind in ('groups', 'teachers', 'rooms')), overlaps
    print(f'Пересечения независимых результатов: {overlaps}.', flush=True)

    first_draft = api.apply(initial)
    rejected = api.apply(stale, 409)
    assert 'черновик расчёта' in rejected['message'], rejected
    assert set(api.drafts()) == {first_draft['id']}, 'Проверка сохранения должна быть атомарной.'
    print('Устаревший результат отклонён. Рассчитываем второй набор с учётом первого черновика.', flush=True)

    updated, second_seconds = api.calculate(calendar, second, args.seconds)
    verify(updated, second, rooms, initial['placed'])
    second_draft = api.apply(updated)
    drafts = api.drafts()
    assert drafts[first_draft['id']]['lessons'] == initial['placed']
    assert drafts[second_draft['id']]['lessons'] == updated['placed']
    assert len(drafts) == 2 and not conflicts(drafts[second_draft['id']]['lessons'], drafts[first_draft['id']]['lessons'])
    assert api.call('GET', '/api/public/version') == public
    summary = {'workloads': len(workloads), 'weeklyTargets': weeks, 'testDimensions': dimensions,
               'first': {'placed': first_draft['lessons'], 'seconds': first_seconds, 'draftId': first_draft['id']},
               'beforeFirstDraft': {'placed': len(stale['placed']), 'seconds': stale_seconds, 'overlaps': overlaps,
                                    'saveStatus': 409},
               'second': {'placed': second_draft['lessons'], 'seconds': second_seconds, 'draftId': second_draft['id']},
               'finalOverlaps': {}, 'publicRevision': public['revision'], 'sourceFixedEventsIncluded': False}
    write(args.output, summary)
    print(json.dumps(summary, ensure_ascii=False), flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--url', default='http://127.0.0.1:8080')
    parser.add_argument('--input', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--seconds', type=int, default=30)
    check(parser.parse_args())
