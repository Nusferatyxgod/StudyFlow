"""Обратимая упаковка всего SQLite-снимка ДГТУ: шаблоны + исходные вхождения.

Не выводит повторения календаря, не объединяет общие пары и не составляет расписание.
"""
import argparse
from contextlib import closing, contextmanager
import gzip
import hashlib
import itertools
import json
from pathlib import Path
import sqlite3


FORMAT = 'studyflow-dgtu-compact-1'
SCHEMA = {
    'metadata': 'CREATE TABLE metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL)',
    'groups': '''CREATE TABLE groups(id INTEGER PRIMARY KEY, name_source TEXT, faculty_id INTEGER,
        faculty_source TEXT, response_state TEXT NOT NULL, row_count INTEGER, source_url TEXT NOT NULL,
        source_captured_at TEXT NOT NULL, source_file TEXT, source_sha256 TEXT)''',
    'lessons': '''CREATE TABLE lessons(group_id INTEGER NOT NULL, source_index INTEGER NOT NULL,
        source_id TEXT, date_source TEXT, starts_at_source TEXT, ends_at_source TEXT, subject_source TEXT,
        teacher_source TEXT, teacher_full_name_source TEXT, teacher_id_source TEXT, room_source TEXT,
        subgroup_source TEXT, week_type_source TEXT, pair_number_source TEXT, replacement_source TEXT,
        source_json TEXT NOT NULL, PRIMARY KEY(group_id, source_index),
        FOREIGN KEY(group_id) REFERENCES groups(id))''',
}
ORDER = {'metadata': 'key', 'groups': 'id', 'lessons': 'group_id,source_index'}
TAG = {'metadata': 'm', 'groups': 'g', 'lessons': 'l'}
OCCURRENCE_KEYS = {'код', 'дата', 'начало', 'конец', 'деньНедели', 'день_недели'}


def encode(value):
    return json.dumps(value, ensure_ascii=False, separators=(',', ':'))


def sha256(path):
    result = hashlib.sha256()
    with path.open('rb') as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b''):
            result.update(chunk)
    return result.hexdigest()


@contextmanager
def source_database(path):
    path = Path(path).resolve(strict=True)
    wal = Path(str(path) + '-wal')
    if wal.exists() and wal.stat().st_size:
        raise ValueError('Нужна завершённая автономная SQLite-копия, а не база с активным WAL.')
    database = sqlite3.connect(path.as_uri() + '?mode=ro', uri=True)
    try:
        database.execute('BEGIN')
        metadata = dict(database.execute('SELECT key,value FROM metadata'))
        if metadata.get('schema') != 'studyflow-dgtu-sqlite-1' or metadata.get('status') != 'complete':
            raise ValueError('Нужен завершённый снимок studyflow-dgtu-sqlite-1.')
        tables = {row[0] for row in database.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'")}
        if tables != set(SCHEMA):
            raise ValueError('Неизвестные таблицы снимка; упаковка остановлена без потери данных.')
        reference = sqlite3.connect(':memory:')
        try:
            for table, sql in SCHEMA.items():
                reference.execute(sql)
                actual = database.execute(f'PRAGMA table_info({table})').fetchall()
                expected = reference.execute(f'PRAGMA table_info({table})').fetchall()
                if [x[1] for x in actual] != [x[1] for x in expected]:
                    raise ValueError(f'Неизвестные столбцы таблицы {table}; упаковка остановлена без потери полей.')
        finally:
            reference.close()
        if database.execute('PRAGMA integrity_check').fetchone()[0] != 'ok':
            raise ValueError('Нарушена целостность SQLite-источника.')
        yield database
    finally:
        database.close()


def source_records(database):
    for table in SCHEMA:
        for row in database.execute(f'SELECT * FROM {table} ORDER BY {ORDER[table]}'):
            yield TAG[table], list(row)


def decoded_records(path):
    """Поток всех исходных записей; до EOF проверяет gzip, счётчики и хеш данных."""
    templates = {}
    counts = {'m': 0, 'g': 0, 'l': 0}
    digest = hashlib.sha256()
    footer = None
    with gzip.open(path, 'rt', encoding='utf-8') as stream:
        header = json.loads(next(stream))
        if len(header) != 2 or header[0] != 'header' or header[1].get('schema') != FORMAT:
            raise ValueError('Неизвестный формат компактного снимка.')
        for line in stream:
            record = json.loads(line)
            if footer is not None:
                raise ValueError('Данные после завершающей записи.')
            tag = record[0]
            if tag == 't':
                _, number, template = record
                if number != len(templates):
                    raise ValueError('Повторный или пропущенный номер шаблона.')
                templates[number] = template
                continue
            if tag == 'footer':
                footer = record[1]
                continue
            if tag == 'l':
                _, group, index, number, columns, patch, original = record
                static, fields, key_order = templates[number]
                values = dict(fields)
                values.update(patch)
                raw = original if original is not None else encode({key: values[key] for key in key_order})
                row = [group, index, *columns, *static, raw]
            elif tag in ('m', 'g'):
                _, row = record
            else:
                raise ValueError('Неизвестный вид записи.')
            counts[tag] += 1
            digest.update((encode([tag, row]) + '\n').encode('utf-8'))
            yield tag, row
    if footer is None or footer.get('counts') != counts or footer.get('templates') != len(templates) or footer.get('dataSha256') != digest.hexdigest():
        raise ValueError('Снимок неполон или не прошёл проверку количества/содержимого записей.')


def verify(snapshot, packed):
    snapshot, packed = Path(snapshot).resolve(strict=True), Path(packed).resolve(strict=True)
    before = sha256(snapshot)
    with gzip.open(packed, 'rt', encoding='utf-8') as stream:
        header = json.loads(next(stream))
    if header[1].get('sourceSha256') != before:
        raise ValueError('Компактный файл относится к другой версии исходной SQLite.')
    counts = {'m': 0, 'g': 0, 'l': 0}
    with source_database(snapshot) as database, closing(decoded_records(packed)) as decoded:
        sentinel = object()
        for expected, actual in itertools.zip_longest(source_records(database), decoded, fillvalue=sentinel):
            if expected != actual:
                raise ValueError('Развёрнутые записи отличаются от исходника; проверка не пройдена.')
            counts[actual[0]] += 1
    if sha256(snapshot) != before:
        raise ValueError('Исходник изменился во время проверки.')
    return {'groups': counts['g'], 'rows': counts['l'], 'verifiedEveryRecord': True}


def pack(snapshot, target):
    snapshot = Path(snapshot).resolve(strict=True)
    target = Path(target).resolve()
    before = sha256(snapshot)
    templates = {}
    digest = hashlib.sha256()
    counts = {'m': 0, 'g': 0, 'l': 0}
    with source_database(snapshot) as database:
        # Эксклюзивное создание не позволяет затронуть исходник или старую упаковку.
        with target.open('xb') as output:
            with gzip.GzipFile(filename='', mode='wb', fileobj=output, mtime=0) as stream:
                def write(record):
                    stream.write((encode(record) + '\n').encode('utf-8'))
                write(['header', {'schema': FORMAT, 'sourceSha256': before}])
                for tag, row in source_records(database):
                    counts[tag] += 1
                    digest.update((encode([tag, row]) + '\n').encode('utf-8'))
                    if tag != 'l':
                        write([tag, row])
                        continue
                    raw = json.loads(row[15])
                    if not isinstance(raw, dict):
                        raise ValueError('Исходная строка занятия должна содержать JSON-объект.')
                    template = [row[6:15], [[key, value] for key, value in raw.items() if key not in OCCURRENCE_KEYS], list(raw)]
                    key = encode(template)
                    if key not in templates:
                        templates[key] = len(templates)
                        write(['t', templates[key], template])
                    patch = [[key, value] for key, value in raw.items() if key in OCCURRENCE_KEYS]
                    # Необычные пробелы, экранирование и формат чисел сохраняются дословно.
                    original = row[15] if encode(raw) != row[15] else None
                    write(['l', row[0], row[1], templates[key], row[2:6], patch, original])
                write(['footer', {'counts': counts, 'templates': len(templates), 'dataSha256': digest.hexdigest()}])
    result = verify(snapshot, target)
    result.update({'templates': len(templates), 'sourceBytes': snapshot.stat().st_size,
                   'compactBytes': target.stat().st_size, 'sourceSha256': before, 'compactSha256': sha256(target)})
    return result


def unpack(packed, target):
    packed, target = Path(packed).resolve(strict=True), Path(target).resolve()
    with target.open('xb'):
        pass
    database = sqlite3.connect(target)
    counts = {'m': 0, 'g': 0, 'l': 0}
    try:
        database.execute('BEGIN')
        for sql in SCHEMA.values():
            database.execute(sql)
        tables = {tag: table for table, tag in TAG.items()}
        with closing(decoded_records(packed)) as decoded:
            for tag, row in decoded:
                table = tables[tag]
                database.execute(f'INSERT INTO {table} VALUES ({",".join("?" for _ in row)})', row)
                counts[tag] += 1
        database.execute('CREATE INDEX lessons_date_group ON lessons(date_source,group_id)')
        database.execute('CREATE INDEX lessons_teacher ON lessons(teacher_full_name_source)')
        database.execute('CREATE INDEX lessons_room ON lessons(room_source)')
        if database.execute('PRAGMA integrity_check').fetchone()[0] != 'ok':
            raise ValueError('Не прошла проверка развёрнутой SQLite.')
        database.commit()
    except Exception:
        database.rollback()
        raise
    finally:
        database.close()
    return {'groups': counts['g'], 'rows': counts['l'], 'integrity': 'ok'}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest='command', required=True)
    command = commands.add_parser('pack')
    command.add_argument('--snapshot', type=Path, required=True)
    command.add_argument('--out', type=Path, required=True)
    command = commands.add_parser('verify')
    command.add_argument('--snapshot', type=Path, required=True)
    command.add_argument('--compact', type=Path, required=True)
    command = commands.add_parser('unpack')
    command.add_argument('--compact', type=Path, required=True)
    command.add_argument('--out', type=Path, required=True)
    args = parser.parse_args()
    result = pack(args.snapshot, args.out) if args.command == 'pack' else verify(args.snapshot, args.compact) if args.command == 'verify' else unpack(args.compact, args.out)
    print(json.dumps(result, ensure_ascii=False, indent=2))


if __name__ == '__main__':
    main()
