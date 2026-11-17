"""Синтетический прогон упаковки (не составления расписания) на 500 000 строк.

Все файлы создаются в новой временной папке и удаляются после проверки.
"""
import argparse
import datetime as dt
import json
from pathlib import Path
import sqlite3
import tempfile
import time

import compact_dgtu_snapshot as compact


def run(rows):
    with tempfile.TemporaryDirectory(prefix='studyflow-compact-') as temporary:
        root = Path(temporary)
        source = root / 'synthetic.sqlite'
        database = sqlite3.connect(source)
        try:
            for sql in compact.SCHEMA.values():
                database.execute(sql)
            database.executemany('INSERT INTO metadata VALUES (?,?)', [
                ('schema', 'studyflow-dgtu-sqlite-1'), ('status', 'complete'),
                ('description', 'Синтетические данные; не расписание ДГТУ')])
            for group in range((rows + 1999) // 2000):
                count = min(2000, rows - group * 2000)
                database.execute('INSERT INTO groups VALUES (?,?,?,?,?,?,?,?,?,?)',
                                 (group, f'Группа {group}', None, None, 'success', count,
                                  'https://example.invalid', '2034-09-04', f'{group}.json', None))
                def lessons():
                    for i in range(count):
                        subject = i % 16
                        teacher = (group % 20) * 16 + subject
                        room = (group + subject) % 100
                        date = str(dt.date(2034, 9, 4) + dt.timedelta(days=i // 8))
                        minute = 8 * 60 + i % 8 * 95
                        start, end = f'{minute // 60:02}:{minute % 60:02}', f'{(minute + 90) // 60:02}:{(minute + 90) % 60:02}'
                        raw = {'код': group * 2000 + i, 'дата': date, 'начало': start, 'конец': end,
                               'дисциплина': f'Дисциплина {subject}', 'преподаватель': f'Преподаватель {teacher}',
                               'фиоПреподавателя': f'Полное имя {teacher}', 'кодПреподавателя': teacher,
                               'аудитория': f'Аудитория {room}', 'номерПодгруппы': i % 3,
                               'типНедели': None, 'номерЗанятия': i % 8 + 1, 'замена': i % 997 == 0,
                               'неизвестныеДанные': {'исходныйТекст': 'Дополнительные сведения сохраняются полностью', 'флаг': False}}
                        yield (group, i, str(raw['код']), date, start, end, raw['дисциплина'], raw['преподаватель'],
                               raw['фиоПреподавателя'], str(teacher), raw['аудитория'], str(i % 3), None,
                               str(i % 8 + 1), json.dumps(raw['замена']), compact.encode(raw))
                database.executemany('INSERT INTO lessons VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)', lessons())
            database.commit()
        finally:
            database.close()
        before = compact.sha256(source)
        started = time.perf_counter()
        report = compact.pack(source, root / 'compact.jsonl.gz')
        report['packAndVerifySeconds'] = round(time.perf_counter() - started, 3)
        started = time.perf_counter()
        expanded = root / 'expanded.sqlite'
        restored = compact.unpack(root / 'compact.jsonl.gz', expanded)
        report['unpackSeconds'] = round(time.perf_counter() - started, 3)
        # Сравнение всех значений независимо от внутренних хешей упаковщика.
        with compact.source_database(source) as original, compact.source_database(expanded) as copy:
            for table, order in compact.ORDER.items():
                left = original.execute(f'SELECT * FROM {table} ORDER BY {order}')
                right = copy.execute(f'SELECT * FROM {table} ORDER BY {order}')
                while True:
                    batch = left.fetchmany(1000)
                    other = right.fetchmany(1000)
                    assert batch == other, table
                    if not batch:
                        break
        assert report['rows'] == restored['rows'] == rows
        assert compact.sha256(source) == before
        report.update({'synthetic': True, 'independentRoundTrip': 'passed',
                       'sizePercent': round(100 * report['compactBytes'] / report['sourceBytes'], 2)})
        return report


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--rows', type=int, default=500000)
    args = parser.parse_args()
    if not 1 <= args.rows <= 1000000:
        parser.error('--rows должен быть в пределах 1–1000000')
    print(json.dumps(run(args.rows), ensure_ascii=False, indent=2))
