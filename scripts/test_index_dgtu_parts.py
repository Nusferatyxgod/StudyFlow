import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import index_dgtu_parts as indexer


class IndexTests(unittest.TestCase):
    def test_index_maps_groups_and_retains_absent_faculty(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            raw, parts = root / 'raw', root / 'parts'
            raw.mkdir(); parts.mkdir(); (parts / 'part-1').mkdir()
            groups = [{'groupId': 1, 'groupName': 'А \r\n', 'faculty': None, 'facultyId': None, 'state': 'success', 'lessonRows': 1}, {'groupId': 2, 'groupName': 'Б', 'faculty': 'Ф', 'facultyId': 4, 'state': 'failed', 'lessonRows': None}]
            (raw / 'manifest.json').write_text(json.dumps({'groups': groups}), encoding='utf-8')
            (parts / 'parts-report.json').write_text(json.dumps({'parts': [{'directory': 'part-1'}], 'omittedFailedGroupIds': [2]}), encoding='utf-8')
            (parts / 'part-1' / 'groups.json').write_text(json.dumps({'items': [{'sourceId': '1', 'name': 'А'}]}), encoding='utf-8')
            with patch.object(sys, 'argv', ['index', '--snapshot', str(raw), '--parts', str(parts)]):
                indexer.main()
            result = json.loads((parts / 'group-index.json').read_text(encoding='utf-8'))['groups']
            self.assertEqual(len(result), 2)
            self.assertIsNone(next(row for row in result if row['groupId'] == 1)['faculty'])
            self.assertEqual(next(row for row in result if row['groupId'] == 1)['sourceGroupName'], 'А \r\n')
            self.assertIsNone(next(row for row in result if row['groupId'] == 2)['part'])
            with patch.object(sys, 'argv', ['index', '--snapshot', str(raw), '--parts', str(parts)]):
                with self.assertRaises(FileExistsError):
                    indexer.main()

if __name__ == '__main__':
    unittest.main()
