"""Проверка целостности сырого снимка ДГТУ и сводка реальных полей источника."""
import argparse
from collections import Counter
from datetime import date
import hashlib
import json
from pathlib import Path


def main():
    arguments = argparse.ArgumentParser()
    arguments.add_argument('snapshot', type=Path)
    arguments.add_argument('--out', required=True, type=Path)
    args = arguments.parse_args()
    root = args.snapshot.resolve()
    manifest = json.loads((root / 'manifest.json').read_text(encoding='utf-8'))
    if manifest.get('schema') != 'studyflow-dgtu-raw-snapshot-1':
        raise ValueError('Неизвестная схема снимка.')
    checked = set()
    def content(meta):
        if meta.get('file') is None:
            return None
        path = (root / meta['file']).resolve()
        if not path.is_relative_to(root) or not path.is_file():
            raise ValueError(f'Недопустимый или отсутствующий путь: {meta["file"]}')
        body = path.read_bytes()
        if hashlib.sha256(body).hexdigest() != meta.get('sha256'):
            raise ValueError(f'Не совпадает SHA-256: {meta["file"]}')
        checked.add(str(path.relative_to(root)))
        return body
    for meta in manifest['baseSources'] + manifest['groups']:
        for attempt in meta.get('attempts', []):
            content(attempt)
        content(meta)
    base = {entry['kind']: entry for entry in manifest['baseSources']}
    group_catalog = json.loads(content(base['groups']))['data']
    group_ids = [row['id'] for row in group_catalog]
    records = manifest['groups']
    record_ids = [row['groupId'] for row in records]
    if len(set(group_ids)) != len(group_ids) or len(set(record_ids)) != len(record_ids) or set(group_ids) != set(record_ids) or len(records) != manifest['groupCount']:
        raise ValueError('Список групп не совпадает с каталогом источника.')
    states = Counter(item['state'] for item in records)
    rows = 0
    dates = []
    years = Counter()
    non_objects = 0
    for item in records:
        body = content(item)
        if item['state'] == 'failed':
            continue
        parsed = json.loads(body)
        lessons = parsed['data']['rasp']
        if not isinstance(lessons, list) or len(lessons) != item['lessonRows'] or (item['state'] == 'empty') != (len(lessons) == 0):
            raise ValueError(f'Не совпадает состояние или число строк группы {item["groupId"]}')
        rows += len(lessons)
        for lesson in lessons:
            if not isinstance(lesson, dict):
                non_objects += 1
                continue
            years[str(lesson.get('учебныйГод'))] += 1
            value = str(lesson.get('дата') or '')[:10]
            try:
                dates.append(date.fromisoformat(value).isoformat())
            except ValueError:
                pass
    expected = {'success': states['success'], 'empty': states['empty'], 'failed': states['failed'], 'rows': rows}
    if expected != manifest['counts'] or manifest['completeForListedGroups'] != (states['failed'] == 0):
        raise ValueError('Итоговые счётчики не совпадают с ответами.')
    facets = Counter(str(row.get('facul') or 'Не указан') for row in group_catalog)
    report = {'verifiedAt': __import__('datetime').datetime.now(__import__('datetime').timezone.utc).isoformat(), 'source': manifest['source'], 'academicYear': manifest['academicYear'], 'startedAt': manifest['startedAt'], 'finishedAt': manifest['finishedAt'], 'groups': len(records), 'counts': expected, 'completeForListedGroups': manifest['completeForListedGroups'], 'filesSha256Checked': len(checked), 'observedDateRange': {'from': min(dates) if dates else None, 'to': max(dates) if dates else None}, 'sourceYears': dict(years), 'nonObjectRows': non_objects, 'groupsByFacultyLabel': dict(sorted(facets.items())), 'groupsWithoutFacultyId': sum(row.get('facultyID') is None for row in group_catalog), 'failedGroupIds': [item['groupId'] for item in records if item['state'] == 'failed'], 'notes': ['Полнота относится только к группам, полученным в списке API, а не ко всем подразделениям университета.', 'Снимок собран в течение промежутка времени; он не обновляется автоматически.', 'Один ответ на группу может содержать строки общих занятий, дублирующие ответ другой группы.']}
    with args.out.open('x', encoding='utf-8') as output:
        json.dump(report, output, ensure_ascii=False, indent=2)
        output.write('\n')
    print(json.dumps({key: report[key] for key in ('groups', 'counts', 'completeForListedGroups', 'filesSha256Checked', 'observedDateRange', 'sourceYears', 'groupsWithoutFacultyId')}, ensure_ascii=False, indent=2))


if __name__ == '__main__':
    main()
