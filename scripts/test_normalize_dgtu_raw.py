import hashlib
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

import dgtu_parser
import normalize_dgtu_raw as converter


class HtmlResponse:
    status = 200
    def __enter__(self): return self
    def __exit__(self, *args): return False
    def read(self): return b'<a href="?f=facultet&amp;id=34">Faculty</a>'


class ConverterTests(unittest.TestCase):
    def test_split_preserves_sources_and_unknown_faculty(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / 'source'
            root.mkdir()
            (root / 'raw' / 'schedules').mkdir(parents=True)
            def save(file, value, kind):
                data = json.dumps(value, ensure_ascii=False).encode('utf-8')
                (root / file).write_bytes(data)
                return {'kind': kind, 'url': 'https://edu.donstu.ru/api/' + kind, 'status': 200, 'file': file, 'sha256': hashlib.sha256(data).hexdigest(), 'capturedAt': '2026-11-09T10:00:00+03:00'}
            groups = {'data': [{'id': 1, 'name': 'А', 'facultyID': 34, 'facul': 'ИиВТ', 'yearName': '2026-2027'}, {'id': 2, 'name': 'Нет', 'facultyID': None, 'facul': None, 'yearName': '2026-2027'}]}
            base = [save('raw/groups.json', groups, 'groups'), save('raw/teachers.json', {'data': []}, 'teachers'), save('raw/rooms.json', {'data': []}, 'rooms')]
            lesson = {'код': 7, 'дисциплина': 'Лек Тест', 'дата': '2026-11-09T00:00:00', 'начало': '09:00', 'конец': '10:30', 'номерПодгруппы': 0, 'учебныйГод': '2026-2027'}
            schedules = []
            for group, lessons in [(1, [lesson]), (2, [])]:
                meta = save(f'raw/schedules/group-{group}.json', {'data': {'rasp': lessons}}, 'rasp')
                schedules.append({'groupId': group, 'state': 'success' if lessons else 'empty', 'lessonRows': len(lessons), **meta})
            manifest = {'schema': 'studyflow-dgtu-raw-snapshot-1', 'academicYear': '2026-2027', 'completeForListedGroups': True, 'baseSources': base, 'groups': schedules, 'startedAt': '2026-11-09T10:00:00+03:00', 'finishedAt': '2026-11-09T10:05:00+03:00', 'groupCount': 2, 'counts': {'rows': 1}}
            (root / 'manifest.json').write_text(json.dumps(manifest), encoding='utf-8')
            out = Path(temporary) / 'parts'
            with patch.object(sys, 'argv', ['convert', '--snapshot', str(root), '--out', str(out), '--batch-size', '1']), patch.object(converter.urllib.request, 'urlopen', return_value=HtmlResponse()), patch.object(dgtu_parser, 'fetch'), patch.object(dgtu_parser, 'TARGET_FACULTIES'):
                converter.main()
            report = json.loads((out / 'parts-report.json').read_text(encoding='utf-8'))
            self.assertEqual((report['totalGroups'], report['totalRows']), (2, 1))
            self.assertTrue(report['allPartsVerified'])
            self.assertFalse(report['allPartsCheckedByStudyFlowImporter'])
            unknown = json.loads((out / 'faculty-unknown-part-001/groups.json').read_text(encoding='utf-8'))
            self.assertIsNone(unknown['items'][0]['facultyId'])
            self.assertEqual((out / 'faculty-34-part-001/raw/schedules/group-1.json').read_bytes(), (root / 'raw/schedules/group-1.json').read_bytes())


if __name__ == '__main__':
    unittest.main()
