import gzip
from contextlib import contextmanager
import hashlib
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
import unittest
from unittest.mock import patch

import build_dgtu_sqlite as builder
import compact_dgtu_snapshot as compact


@contextmanager
def opened_database(path):
    database = sqlite3.connect(path)
    try:
        with database:
            yield database
    finally:
        database.close()


class CompactSnapshotTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        rows = []
        for i in range(240):
            row = {'код': i, 'дата': f'2034-09-{i % 28 + 1:02}T00:00:00', 'начало': '09:00', 'конец': '10:30',
                   'дисциплина': 'Математика', 'преподаватель': 'Преподаватель', 'фиоПреподавателя': 'Полное имя',
                   'кодПреподавателя': 41, 'аудитория': '1-101', 'номерПодгруппы': i % 2,
                   'типНедели': None, 'номерЗанятия': 1, 'замена': i % 3 == 0,
                   'неизвестноеПоле': {'исходное': [0, False, None, 'строка\nтекст']}}
            if i % 5 == 0:
                row.pop('типНедели')
            rows.append(row)
        body = json.dumps({'data': {'rasp': rows}}, ensure_ascii=False).encode()
        (self.root / 'group.json').write_bytes(body)
        empty = b'{"data":{"rasp":[]}}'
        (self.root / 'empty.json').write_bytes(empty)
        groups = []
        for number in range(1, 5):
            filename = 'group.json' if number < 3 else 'empty.json'
            groups.append({'groupId': number, 'groupName': f'Группа {number}', 'facultyId': None,
                           'faculty': None, 'state': 'failed' if number == 4 else 'success',
                           'lessonRows': 240 if number < 3 else None if number == 4 else 0,
                           'url': 'https://example.invalid/group', 'capturedAt': '2034-09-04',
                           'file': filename, 'sha256': hashlib.sha256((self.root / filename).read_bytes()).hexdigest()})
        manifest = {'schema': 'studyflow-dgtu-raw-snapshot-1', 'source': 'https://example.invalid',
                    'academicYear': '2034-2035', 'startedAt': '2034-09-04', 'finishedAt': '2034-09-04',
                    'completeForListedGroups': False, 'groups': groups, 'groupCount': 4, 'counts': {'rows': 480}}
        (self.root / 'manifest.json').write_text(json.dumps(manifest), encoding='utf-8')
        self.source = self.root / 'schedule.sqlite'
        self.packed = self.root / 'schedule.sfcompact.jsonl.gz'
        with patch.object(sys, 'argv', ['build', '--snapshot', str(self.root), '--out', str(self.source)]):
            builder.main()
        # Сохраняем даже нестандартную текстовую запись исходного JSON, не только её смысл.
        with opened_database(self.source) as database:
            database.execute('UPDATE lessons SET source_json=? WHERE group_id=1 AND source_index=0',
                             (json.dumps(rows[0], ensure_ascii=True, indent=2),))

    def test_every_record_survives_templates_and_expansion(self):
        before = compact.sha256(self.source)
        report = compact.pack(self.source, self.packed)
        self.assertEqual(report['rows'], 480)
        self.assertEqual(report['groups'], 4)
        self.assertTrue(report['verifiedEveryRecord'])
        self.assertLess(report['templates'], 20)
        self.assertLess(report['compactBytes'], report['sourceBytes'])
        expanded = self.root / 'expanded.sqlite'
        self.assertEqual(compact.unpack(self.packed, expanded)['rows'], 480)
        with compact.source_database(self.source) as original, compact.source_database(expanded) as restored:
            for table, order in compact.ORDER.items():
                self.assertEqual(original.execute(f'SELECT * FROM {table} ORDER BY {order}').fetchall(),
                                 restored.execute(f'SELECT * FROM {table} ORDER BY {order}').fetchall())
        self.assertEqual(compact.sha256(self.source), before)
        # Обе группы остаются отдельными, одинаковые общие пары не склеены.
        with opened_database(expanded) as database:
            self.assertEqual(database.execute('SELECT group_id,count(*) FROM lessons GROUP BY group_id').fetchall(), [(1, 240), (2, 240)])

    def test_never_overwrites_existing_source_or_outputs(self):
        compact.pack(self.source, self.packed)
        for target in (self.source, self.packed):
            before = compact.sha256(target)
            with self.assertRaises(FileExistsError):
                compact.pack(self.source, target)
            with self.assertRaises(FileExistsError):
                compact.unpack(self.packed, target)
            self.assertEqual(compact.sha256(target), before)

    def test_rejects_truncated_and_modified_data(self):
        compact.pack(self.source, self.packed)
        lines = gzip.decompress(self.packed.read_bytes()).decode().splitlines()
        no_footer = self.root / 'unfinished.gz'
        no_footer.write_bytes(gzip.compress(('\n'.join(lines[:-1]) + '\n').encode()))
        with self.assertRaises(ValueError):
            list(compact.decoded_records(no_footer))
        corrupted = self.root / 'corrupted.gz'
        for number, line in enumerate(lines):
            record = json.loads(line)
            if record[0] == 'l':
                record[4][1] = 'другая дата'
                lines[number] = compact.encode(record)
                break
        corrupted.write_bytes(gzip.compress(('\n'.join(lines) + '\n').encode()))
        with self.assertRaises(ValueError):
            list(compact.decoded_records(corrupted))
        failed = self.root / 'failed.sqlite'
        with self.assertRaises(ValueError):
            compact.unpack(corrupted, failed)
        with opened_database(failed) as database:
            self.assertEqual(database.execute("SELECT count(*) FROM sqlite_master WHERE name='metadata'").fetchone()[0], 0)

    def test_rejects_other_source_and_unknown_schema(self):
        compact.pack(self.source, self.packed)
        with opened_database(self.source) as database:
            database.execute("UPDATE metadata SET value='changed' WHERE key='academicYear'")
        with self.assertRaises(ValueError):
            compact.verify(self.source, self.packed)
        with opened_database(self.source) as database:
            database.execute('CREATE TABLE additional_source(value TEXT)')
        target = self.root / 'unknown.gz'
        with self.assertRaises(ValueError):
            compact.pack(self.source, target)
        self.assertFalse(target.exists())
        with opened_database(self.source) as database:
            database.execute('DROP TABLE additional_source')
            database.execute('ALTER TABLE lessons ADD COLUMN extra_source TEXT')
        with self.assertRaises(ValueError):
            compact.pack(self.source, target)
        self.assertFalse(target.exists())


if __name__ == '__main__':
    unittest.main()
