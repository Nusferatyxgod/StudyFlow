import gzip
import json
from pathlib import Path
import tempfile
import unittest

from dgtu_public_archive import catalog_rows, CATALOG_BATCHES


class ReleaseCatalogTests(unittest.TestCase):
    def archive(self, root, anonymized):
        path = Path(root) / 'archive.jsonl.gz'
        with gzip.open(path, 'wt', encoding='utf-8') as out:
            records = [
                {'groups':['Group A','Group B'], 'snapshotDate':'2026-11-09',
                 'teachersAnonymized':anonymized},
                {'teacher':'Teacher A', 'room':'Room 1', 'subject':'Subject A'},
                {'teacher':'Teacher A', 'room':'Room 1', 'subject':'Subject A'},
                {'teacher':'', 'room':'+', 'subject':'x' * 151},
            ]
            for record in records:
                out.write(json.dumps(record) + '\n')
        return path

    def test_archive_labels_only_and_stable_identifiers(self):
        with tempfile.TemporaryDirectory() as root:
            path = self.archive(root, False)
            rows, excluded, date = catalog_rows(path)
            self.assertEqual(date, '2026-11-09')
            self.assertEqual(set(rows['groups']), {'Group A','Group B'})
            self.assertEqual(set(rows['teachers']), {'Teacher A'})
            self.assertEqual(set(rows['rooms']), {'Room 1'})
            self.assertEqual(set(rows['subjects']), {'Subject A'})
            self.assertEqual(set(rows['rooms']['Room 1']), {'id','label','snapshotDate'})
            self.assertEqual(set(rows['groups']['Group A']), {'id','name','snapshotDate'})
            self.assertEqual(excluded, {'groups':0,'teachers':0,'rooms':1,'subjects':1})
            self.assertEqual(rows, catalog_rows(path)[0])
            self.assertCountEqual([k for batch in CATALOG_BATCHES for k in batch], rows)

    def test_anonymous_teacher_labels_are_not_catalog_identities(self):
        with tempfile.TemporaryDirectory() as root:
            rows, _, _ = catalog_rows(self.archive(root, True))
            self.assertEqual(rows['teachers'], {})


if __name__ == '__main__':
    unittest.main()
