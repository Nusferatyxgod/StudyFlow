"""Оценить наблюдаемый объём по одной группе без изменения базы или StudyFlow."""
import argparse
from collections import defaultdict
from datetime import date, datetime
import json
from pathlib import Path
import sqlite3


def estimate(database, group_id, first_day, last_day):
    if first_day > last_day:
        raise ValueError('Начало периода позже окончания.')
    database = Path(database).resolve(strict=True)
    connection = sqlite3.connect(database.as_uri() + '?mode=ro', uri=True)
    connection.row_factory = sqlite3.Row
    try:
        connection.execute('BEGIN')
        metadata = dict(connection.execute('SELECT key, value FROM metadata'))
        if metadata.get('schema') != 'studyflow-dgtu-sqlite-1' or metadata.get('status') != 'complete':
            raise ValueError('Нужна завершённая SQLite-копия снимка ДГТУ известной схемы.')
        group = connection.execute('SELECT id, name_source, response_state, row_count, source_url, source_captured_at, source_file, source_sha256 FROM groups WHERE id = ?', (group_id,)).fetchone()
        if group is None:
            raise ValueError('Группа с таким ID отсутствует в снимке.')
        if group['response_state'] not in ('success', 'empty'):
            raise ValueError('Исходный ответ группы не получен успешно; оценка недоступна.')
        rows = connection.execute('SELECT source_index, source_id, date_source, subject_source, subgroup_source, replacement_source, source_json FROM lessons WHERE group_id = ? ORDER BY source_index', (group_id,)).fetchall()
        if group['row_count'] != len(rows):
            raise ValueError('Число строк не совпадает с исходными метаданными группы.')
        buckets = defaultdict(list)
        invalid_dates = []
        outside = 0
        for row in rows:
            try:
                day = datetime.fromisoformat(row['date_source']).date()
            except (TypeError, ValueError):
                invalid_dates.append({'source_index': row['source_index'], 'date_source': row['date_source']})
                continue
            if not first_day <= day <= last_day:
                outside += 1
                continue
            original = json.loads(row['source_json'])
            if not isinstance(original, dict):
                raise ValueError('Исходная строка не является объектом.')
            # Текст дисциплины, подгруппу и обозначение группы не нормализуем и не объединяем.
            label = original.get('группа')
            if label is not None and not isinstance(label, str):
                label = json.dumps(label, ensure_ascii=False, sort_keys=True)
            key = (row['subject_source'], row['subgroup_source'], label)
            buckets[key].append({'source_index': row['source_index'], 'source_id': row['source_id'],
                                 'date_source': row['date_source'], 'replacement_source': row['replacement_source'],
                                 'source': original})
        estimates = []
        for (subject, subgroup, label), observed in sorted(buckets.items(), key=lambda item: tuple(str(x or '') for x in item[0])):
            estimates.append({'subject_source': subject, 'subgroup_source': subgroup, 'group_label_source': label,
                              'observed_rows': len(observed), 'estimated_academic_hours': 2 * len(observed), 'rows': observed})
        return {'schema': 'studyflow-observed-hours-estimate-1',
                'status': 'approximation_from_observed_schedule',
                'notice': 'Оценка по строкам снимка, а не подтверждённый учебный план. Повторы и замены не исключены; наличие плана не проверено. Каждая строка принята за одну пару из двух учебных часов.',
                'period': {'from': first_day.isoformat(), 'to': last_day.isoformat()},
                'snapshot': {'database': str(database), 'metadata': metadata, 'group': dict(group)},
                'coverage': {'source_rows': len(rows), 'included_rows': sum(len(x) for x in buckets.values()),
                             'outside_period': outside, 'invalid_dates': invalid_dates},
                'estimates': estimates}
    finally:
        connection.close()


def main():
    parser = argparse.ArgumentParser(description='Оценка по наблюдённым парам, не учебный план.')
    parser.add_argument('--database', type=Path, required=True)
    parser.add_argument('--group-id', type=int, required=True)
    parser.add_argument('--from', dest='first_day', type=date.fromisoformat, required=True)
    parser.add_argument('--to', dest='last_day', type=date.fromisoformat, required=True)
    parser.add_argument('--out', type=Path, required=True)
    args = parser.parse_args()
    result = estimate(args.database, args.group_id, args.first_day, args.last_day)
    with args.out.open('x', encoding='utf-8') as output:
        json.dump(result, output, ensure_ascii=False, indent=2)
    print(f"Сохранено строк за период: {result['coverage']['included_rows']}; файл: {args.out}")


if __name__ == '__main__':
    main()
