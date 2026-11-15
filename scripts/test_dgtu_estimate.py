import json
from contextlib import closing
from datetime import date
from pathlib import Path
import sqlite3
import tempfile
import unittest

from estimate_dgtu_hours import estimate


class EstimateTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.path = Path(self.temp.name) / 'test.sqlite'
        with closing(sqlite3.connect(self.path)) as db:
            db.executescript('''
                CREATE TABLE metadata(key TEXT, value TEXT);
                INSERT INTO metadata VALUES ('schema','studyflow-dgtu-sqlite-1'),('status','complete');
                CREATE TABLE groups(id INTEGER, name_source TEXT, response_state TEXT, row_count INTEGER,
                    source_url TEXT, source_captured_at TEXT, source_file TEXT, source_sha256 TEXT);
                INSERT INTO groups VALUES (1,'Группа','success',5,'url','date','file','hash');
                CREATE TABLE lessons(group_id INTEGER, source_index INTEGER, source_id TEXT, date_source TEXT,
                    subject_source TEXT, subgroup_source TEXT, replacement_source TEXT, source_json TEXT);
            ''')
            entries = [
                (0, '2026-09-01T08:30:00', 'лек Предмет', '0', 'Группа', False),
                (1, '2026-09-02', 'лек Предмет', '0', 'Группа', True),
                (2, '2026-09-03', 'лек Предмет', '0', 'Группа п/г 1', False),
                (3, '2026-10-01', 'пр Предмет', '1', 'Группа', False),
                (4, 'неизвестно', 'пр Предмет', '1', 'Группа', False),
            ]
            for index, day, subject, subgroup, label, replacement in entries:
                original = {'группа': label, 'замена': replacement, 'код': index}
                db.execute('INSERT INTO lessons VALUES (?,?,?,?,?,?,?,?)',
                           (1, index, str(index), day, subject, subgroup, json.dumps(replacement), json.dumps(original, ensure_ascii=False)))
            db.commit()

    def tearDown(self):
        self.temp.cleanup()

    def test_preserves_observations_and_does_not_merge_subgroup_labels(self):
        result = estimate(self.path, 1, date(2026, 9, 1), date(2026, 9, 30))
        self.assertEqual(result['status'], 'approximation_from_observed_schedule')
        self.assertEqual(result['coverage']['included_rows'], 3)
        self.assertEqual(result['coverage']['outside_period'], 1)
        self.assertEqual(result['coverage']['invalid_dates'][0]['source_index'], 4)
        self.assertEqual(sorted(x['estimated_academic_hours'] for x in result['estimates']), [2, 4])
        full_group = next(x for x in result['estimates'] if x['group_label_source'] == 'Группа')
        self.assertTrue(full_group['rows'][1]['source']['замена'])
        self.assertEqual(result['snapshot']['group']['source_sha256'], 'hash')

    def test_rejects_incomplete_missing_and_inconsistent_snapshots(self):
        with self.assertRaisesRegex(ValueError, 'отсутствует'):
            estimate(self.path, 2, date(2026, 9, 1), date(2026, 9, 30))
        with self.assertRaisesRegex(ValueError, 'позже'):
            estimate(self.path, 1, date(2026, 10, 1), date(2026, 9, 1))
        with closing(sqlite3.connect(self.path)) as db:
            db.execute("UPDATE metadata SET value='building' WHERE key='status'")
            db.commit()
        with self.assertRaisesRegex(ValueError, 'завершённая'):
            estimate(self.path, 1, date(2026, 9, 1), date(2026, 9, 30))
        with closing(sqlite3.connect(self.path)) as db:
            db.execute("UPDATE metadata SET value='complete' WHERE key='status'")
            db.execute('UPDATE groups SET row_count=2')
            db.commit()
        with self.assertRaisesRegex(ValueError, 'Число строк'):
            estimate(self.path, 1, date(2026, 9, 1), date(2026, 9, 30))
        with closing(sqlite3.connect(self.path)) as db:
            db.execute("UPDATE groups SET row_count=5, response_state='failed'")
            db.commit()
        with self.assertRaisesRegex(ValueError, 'не получен успешно'):
            estimate(self.path, 1, date(2026, 9, 1), date(2026, 9, 30))


if __name__ == '__main__':
    unittest.main()
