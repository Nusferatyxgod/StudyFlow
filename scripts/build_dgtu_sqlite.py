"""Собрать локальную SQLite-копию сырого снимка без изменения источника и StudyFlow."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import sqlite3


def main():
    arguments = argparse.ArgumentParser()
    arguments.add_argument('--snapshot', required=True, type=Path)
    arguments.add_argument('--out', required=True, type=Path)
    args = arguments.parse_args()
    root = args.snapshot.resolve()
    manifest = json.loads((root / 'manifest.json').read_text(encoding='utf-8'))
    if manifest.get('schema') != 'studyflow-dgtu-raw-snapshot-1':
        raise ValueError('Неизвестная схема снимка.')
    target = args.out.resolve()
    # Эксклюзивное создание: существующие базы и резервные копии не затрагиваются.
    descriptor = os.open(target, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    os.close(descriptor)
    connection = sqlite3.connect(target)
    try:
        connection.executescript('''
            CREATE TABLE metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE groups(id INTEGER PRIMARY KEY, name_source TEXT, faculty_id INTEGER, faculty_source TEXT,
                response_state TEXT NOT NULL, row_count INTEGER, source_url TEXT NOT NULL,
                source_captured_at TEXT NOT NULL, source_file TEXT, source_sha256 TEXT);
            CREATE TABLE lessons(group_id INTEGER NOT NULL, source_index INTEGER NOT NULL, source_id TEXT,
                date_source TEXT, starts_at_source TEXT, ends_at_source TEXT, subject_source TEXT,
                teacher_source TEXT, teacher_full_name_source TEXT, teacher_id_source TEXT, room_source TEXT,
                subgroup_source TEXT, week_type_source TEXT, pair_number_source TEXT, replacement_source TEXT,
                source_json TEXT NOT NULL, PRIMARY KEY(group_id, source_index), FOREIGN KEY(group_id) REFERENCES groups(id));
        ''')
        metadata = {'status': 'building', 'schema': 'studyflow-dgtu-sqlite-1', 'source': manifest['source'], 'academicYear': manifest['academicYear'], 'startedAt': manifest['startedAt'], 'finishedAt': manifest['finishedAt'], 'completeForListedGroups': str(manifest['completeForListedGroups']).lower(), 'description': 'Сырой публичный снимок ДГТУ; строки разных групп не объединены.'}
        connection.executemany('INSERT INTO metadata(key,value) VALUES (?,?)', metadata.items())
        total = 0
        for number, group in enumerate(manifest['groups'], 1):
            connection.execute('INSERT INTO groups VALUES (?,?,?,?,?,?,?,?,?,?)', (group['groupId'], group['groupName'], group['facultyId'], group['faculty'], group['state'], group['lessonRows'], group['url'], group['capturedAt'], group['file'], group['sha256']))
            if group['state'] == 'failed':
                continue
            path = (root / group['file']).resolve()
            if not path.is_relative_to(root):
                raise ValueError('Путь исходного ответа находится вне снимка.')
            data = path.read_bytes()
            if hashlib.sha256(data).hexdigest() != group['sha256']:
                raise ValueError(f'Не совпадает SHA-256: {group["file"]}')
            lessons = json.loads(data)['data']['rasp']
            if not isinstance(lessons, list) or len(lessons) != group['lessonRows']:
                raise ValueError(f'Не совпадает число исходных строк группы {group["groupId"]}.')
            def value(obj, key):
                item = obj.get(key)
                return None if item is None else str(item)
            records = []
            for position, item in enumerate(lessons):
                if not isinstance(item, dict):
                    raise ValueError(f'Строка группы {group["groupId"]} не является объектом; исходный файл сохранён.')
                records.append((group['groupId'], position, value(item, 'код'), value(item, 'дата'), value(item, 'начало'), value(item, 'конец'), value(item, 'дисциплина'), value(item, 'преподаватель'), value(item, 'фиоПреподавателя'), value(item, 'кодПреподавателя'), value(item, 'аудитория'), value(item, 'номерПодгруппы'), value(item, 'типНедели'), value(item, 'номерЗанятия'), json.dumps(item.get('замена'), ensure_ascii=False), json.dumps(item, ensure_ascii=False, separators=(',', ':'))))
            connection.executemany('INSERT INTO lessons VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)', records)
            total += len(records)
            if number % 250 == 0:
                print(f'В SQLite перенесено групп: {number}/{len(manifest["groups"])}; строк: {total}', flush=True)
        if total != manifest['counts']['rows']:
            raise ValueError('Общее число строк SQLite не совпадает с исходным снимком.')
        connection.executescript('''
            CREATE INDEX lessons_date_group ON lessons(date_source, group_id);
            CREATE INDEX lessons_teacher ON lessons(teacher_full_name_source);
            CREATE INDEX lessons_room ON lessons(room_source);
        ''')
        if connection.execute('SELECT count(*) FROM groups').fetchone()[0] != manifest['groupCount'] or connection.execute('SELECT count(*) FROM lessons').fetchone()[0] != total:
            raise ValueError('Проверка количества записей SQLite не прошла.')
        if connection.execute('PRAGMA integrity_check').fetchone()[0] != 'ok':
            raise ValueError('Проверка целостности SQLite не прошла.')
        connection.execute("UPDATE metadata SET value='complete' WHERE key='status'")
        connection.commit()
        print(json.dumps({'path': str(target), 'groups': manifest['groupCount'], 'rows': total, 'integrity': 'ok'}, ensure_ascii=False), flush=True)
    finally:
        connection.close()

if __name__ == '__main__':
    main()
