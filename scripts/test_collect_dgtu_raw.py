import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

import collect_dgtu_raw as collector


class CollectorTests(unittest.TestCase):
    def test_resume_preserves_successful_responses_and_retries_failure(self):
        calls = []
        fail = [True]
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / 'snapshot'
            def fetch(url, root_dir, prefix):
                calls.append(prefix)
                if prefix.endswith('raspGrouplist'):
                    payload = {'data': [{'id': 1, 'name': 'А', 'facultyID': 1}, {'id': 2, 'name': 'Б', 'facultyID': None}]}
                elif prefix.endswith('raspTeacherlist') or prefix.endswith('raspAudlist'):
                    payload = {'data': []}
                elif prefix.endswith('group-2') and fail[0]:
                    return {'url': url, 'status': 503, 'file': None, 'sha256': None, 'capturedAt': collector.now(), 'attempts': []}, None
                else:
                    payload = {'data': {'rasp': [{'дата': '2026-11-09'}] if prefix.endswith('group-1') else []}}
                data = json.dumps(payload, ensure_ascii=False).encode('utf-8')
                file = prefix + '.json'
                (root_dir / file).write_bytes(data)
                return {'url': url, 'status': 200, 'file': file, 'sha256': collector.digest(data), 'capturedAt': collector.now(), 'attempts': []}, payload
            argv = ['collector', '--out', str(root), '--year', '2026-2027', '--workers', '1']
            with patch.object(sys, 'argv', argv), patch.object(collector, 'get', side_effect=fetch):
                collector.main()
            first = json.loads((root / 'manifest.json').read_text(encoding='utf-8'))
            self.assertEqual(first['counts'], {'success': 1, 'empty': 0, 'failed': 1, 'rows': 1})
            self.assertFalse(first['completeForListedGroups'])
            original = (root / 'raw/schedules/group-1.json').read_bytes()
            calls.clear()
            fail[0] = False
            with patch.object(sys, 'argv', argv + ['--resume']), patch.object(collector, 'get', side_effect=fetch):
                collector.main()
            final = json.loads((root / 'manifest.json').read_text(encoding='utf-8'))
            self.assertEqual(final['counts'], {'success': 1, 'empty': 1, 'failed': 0, 'rows': 1})
            self.assertTrue(final['completeForListedGroups'])
            self.assertEqual((root / 'raw/schedules/group-1.json').read_bytes(), original)
            self.assertEqual(calls, ['raw/schedules/group-2'])
            self.assertEqual(len(list(root.glob('manifest.partial-*.json'))), 1)

    def test_complete_snapshot_cannot_be_overwritten(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / 'snapshot'
            root.mkdir()
            (root / 'collection-state.json').write_text(json.dumps({'schema': 'studyflow-dgtu-collection-state-1', 'year': '2026-2027', 'startedAt': collector.now()}), encoding='utf-8')
            manifest = root / 'manifest.json'
            manifest.write_text('{"completeForListedGroups": true}', encoding='utf-8')
            with patch.object(sys, 'argv', ['collector', '--out', str(root), '--resume']):
                with self.assertRaises(ValueError):
                    collector.main()
            self.assertTrue(manifest.exists())


if __name__ == '__main__':
    unittest.main()
