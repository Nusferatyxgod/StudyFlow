import hashlib
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
import unittest
from unittest.mock import patch
import build_dgtu_sqlite as builder


class SqliteTests(unittest.TestCase):
    def test_sqlite_preserves_source_fields_and_wont_overwrite(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / 'raw'
            root.mkdir()
            payload = {'data': {'rasp': [{'код': 123, 'дата': '2026-11-09T00:00:00', 'номерПодгруппы': 0, 'типНедели': 2, 'неизвестноеПоле': {'значение': 7}}]}}
            body = json.dumps(payload, ensure_ascii=False).encode()
            (root / 'group.json').write_bytes(body)
            group = {'groupId': 1, 'groupName': 'А', 'facultyId': None, 'faculty': None, 'state': 'success', 'lessonRows': 1, 'url': 'https://example.invalid', 'capturedAt': '2026-11-09T10:00:00+03:00', 'file': 'group.json', 'sha256': hashlib.sha256(body).hexdigest()}
            manifest = {'schema': 'studyflow-dgtu-raw-snapshot-1', 'source': 'https://example.invalid', 'academicYear': '2026-2027', 'startedAt': '2026-11-09', 'finishedAt': '2026-11-09', 'completeForListedGroups': True, 'groups': [group], 'groupCount': 1, 'counts': {'rows': 1}}
            (root / 'manifest.json').write_text(json.dumps(manifest, ensure_ascii=False), encoding='utf-8')
            target = Path(temporary) / 'schedule.sqlite'
            argv = ['build', '--snapshot', str(root), '--out', str(target)]
            with patch.object(sys, 'argv', argv):
                builder.main()
            database = sqlite3.connect(target)
            try:
                row = database.execute('SELECT group_id,source_index,week_type_source,source_json FROM lessons').fetchone()
                self.assertEqual(row[:3], (1, 0, '2'))
                self.assertEqual(json.loads(row[3]), payload['data']['rasp'][0])
                self.assertEqual(database.execute("SELECT value FROM metadata WHERE key='status'").fetchone()[0], 'complete')
                self.assertEqual(database.execute('PRAGMA integrity_check').fetchone()[0], 'ok')
            finally:
                database.close()
            with patch.object(sys, 'argv', argv):
                with self.assertRaises(FileExistsError):
                    builder.main()

if __name__ == '__main__':
    unittest.main()
