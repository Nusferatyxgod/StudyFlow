import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile
import verify_dgtu_archives as verifier

class ArchiveTests(unittest.TestCase):
    def test_archive_matches_folder_and_tampering_is_detected(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / 'part').mkdir()
            (root / 'part' / 'data.json').write_text('{"value": 1}', encoding='utf-8')
            (root / 'parts-report.json').write_text(json.dumps({'parts': [{'directory': 'part', 'archive': 'part.zip'}]}), encoding='utf-8')
            with zipfile.ZipFile(root / 'part.zip', 'w') as archive:
                archive.write(root / 'part' / 'data.json', 'data.json')
            with patch.object(sys, 'argv', ['verify', '--parts', str(root), '--out', str(root / 'ok.json')]):
                verifier.main()
            self.assertEqual(json.loads((root / 'ok.json').read_text(encoding='utf-8'))['result'], 'ok')
            (root / 'part' / 'data.json').write_text('{"value": 2}', encoding='utf-8')
            with patch.object(sys, 'argv', ['verify', '--parts', str(root), '--out', str(root / 'bad.json')]):
                with self.assertRaises(ValueError):
                    verifier.main()
            self.assertFalse((root / 'bad.json').exists())

if __name__ == '__main__':
    unittest.main()
