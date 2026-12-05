import copy
import unittest
from urllib.error import HTTPError

from dgtu_archive_enrichment import CatalogApi, analyze, apply_plan, catalog_plan, source_id, verify_review


SUBJECT = 'лаб. Объектно-ориентированное программирование'
FULL = 'Иванов Иван Иванович'
INITIALS = 'Петров П. П.'


def unit_fixture():
    def row(day, teacher=FULL, subject=SUBJECT, room='1-398'):
        return {'date': day, 'teacher': teacher, 'subject': subject, 'room': room}
    return [row('2026-09-01'), row('2026-09-01'), row('2026-09-08'), row('2026-09-15'),
            row('2026-09-08', INITIALS), row('2026-09-15', 'Преподаватель1234'),
            row('2026-09-08', subject='лек. Базы данных', room='1-451'),
            row('2026-09-15', subject='Базы данных', room='1-451')]


def report(rows=None):
    rows = unit_fixture() if rows is None else rows
    return analyze({'schema': 'studyflow-public-archive-v1', 'teachersAnonymized': False,
                    'rowCount': len(rows), 'source': 'https://edu.donstu.ru/', 'snapshotDate': '2026-11-09'},
                   rows, 'test')


def catalog():
    return {
        'subjects': [{'name': SUBJECT, 'id': 100, 'teacherIds': [], 'code': 'LAB-1', 'sourceIds': [source_id(SUBJECT)]}],
        'teachers': [{'name': FULL, 'id': 200, 'sourceIds': [source_id(FULL)]},
                     {'name': INITIALS, 'id': 201, 'sourceIds': [source_id(INITIALS)]}],
        'rooms': [{'name': '1-398', 'id': 300, 'sourceIds': [source_id('1-398')],
                   'capacity': 30, 'equipmentIds': [77], 'equipmentKnown': True}],
    }


class FakeCatalog:
    def __init__(self, state, conflict=False):
        self.state = copy.deepcopy(state)
        self.calls = []
        self.conflict = conflict

    def request(self, method, path, body=None):
        self.calls.append((method, path, body))
        if path == '/api/catalog/snapshot':
            return copy.deepcopy(self.state)
        if path == '/api/catalog/subjects/100':
            if self.conflict:
                raise HTTPError(path, 409, 'changed', None, None)
            assert body['expectedTeacherIds'] == []
            self.state['subjects'][0]['teacherIds'] = body['teacherIds']
            return self.state['subjects'][0]
        if path == '/api/catalog/rooms/300/characteristics?onlyIfAbsent=true':
            if self.conflict:
                raise HTTPError(path, 409, 'changed', None, None)
            self.state['rooms'][0]['characteristics'] = body
            return body
        raise AssertionError(path)


class ArchiveEnrichmentTests(unittest.TestCase):
    def test_exact_observation_and_room_hint_not_equipment(self):
        actual = report()
        observations = {x['teacher']: x['eligibility'] for x in actual['teacherSubjectObservations']}
        self.assertEqual(observations[INITIALS], 'needs_identity_review')
        self.assertEqual(observations['Преподаватель1234'], 'not_full_name')
        full_match = next(x for x in actual['teacherSubjectObservations'] if x['teacher'] == FULL and x['subject'] == SUBJECT)
        self.assertEqual((full_match['eligibility'], full_match['distinctDates']), ('eligible', 3))
        self.assertEqual([x['room'] for x in actual['roomHints']], ['1-398'])
        self.assertEqual(actual['roomHints'][0]['status'], 'needs_verification')
        self.assertEqual(report(list(reversed(unit_fixture()))), actual)

    def test_bindings_preserve_manual_assignment_and_ambiguous_names(self):
        snapshot = catalog()
        snapshot['subjects'][0]['teacherIds'] = [201]
        changes, room_changes, skipped = catalog_plan(report(), snapshot)
        self.assertEqual(changes, [])
        self.assertEqual(skipped['existing_assignments_preserved'], 1)
        self.assertEqual(len(room_changes), 1)
        snapshot = catalog()
        snapshot['teachers'].append({'name': FULL.upper(), 'id': 202, 'sourceIds': [source_id(FULL.upper())]})
        snapshot['rooms'][0]['characteristics'] = {'status': 'confirmed'}
        changes, room_changes, skipped = catalog_plan(report(), snapshot)
        self.assertEqual((changes, room_changes), ([], []))
        self.assertEqual(skipped['missing_or_ambiguous_exact_archive_binding'], 1)
        self.assertEqual(skipped['room_characteristics_preserved'], 1)
        snapshot = catalog()
        snapshot['teachers'][0]['sourceIds'] = []
        self.assertEqual(catalog_plan(report(), snapshot)[0], [])

    def test_room_profiles_use_separate_labs_and_practices_and_dominance(self):
        def row(day, subject, room):
            return {'date': day, 'teacher': '', 'subject': subject, 'room': room}
        samples = []
        days = ('2026-09-01', '2026-09-08', '2026-09-15')
        by_label = {
            '1-411': ['пр. Программирование'] * 3,
            '1-412': ['пр. Программирование'] * 3,
            '1-413': ['лаб. Программирование'] * 3,
            '1-414': ['лек. Программирование'] * 3,
            '1-415': ['неизвестно'] * 3,
            '1-416': ['лаб. Химия'] * 3,
            'Спортзал': ['пр. Физическая культура'] * 3,
        }
        for label, subjects in by_label.items():
            samples.extend(row(day, subject, label) for day, subject in zip(days, subjects))
        samples.extend(row(day, subject, '1-417') for day in days for subject in ('лек. Химия','пр. Химия'))
        snapshot = catalog()
        snapshot['rooms'] = [{'id': i+500, 'name': label, 'sourceIds': [source_id(label)],
                              'roomType': 'Лаборатория' if label == '1-412' else None}
                             for i, label in enumerate([*by_label, '1-417'])]
        _, rooms, _ = catalog_plan(report(samples), snapshot)
        profiles = {r['room']: r['characteristics'] for r in rooms}
        for label, expected in {
            '1-411': 'Практические занятия · по архиву', '1-412': 'ПК', '1-413': 'ПК',
            '1-414': 'Лекции · по архиву', '1-415': 'Назначение не определено · по архиву',
            '1-416': 'Лабораторные занятия · по архиву', 'Спортзал': 'Спортивные занятия · по архиву',
            '1-417': 'Смешанное использование · по архиву',
        }.items():
            self.assertEqual(profiles[label]['profile'], expected)
            self.assertEqual(profiles[label]['status'], 'observed')
            self.assertEqual(profiles[label]['fields'], ['profile'])
        self.assertIn('официальный тип аудитории из этого не следует', profiles['1-413']['reason'])
        self.assertTrue(all('не подтверждает' in p['reason'] for p in profiles.values()))

    def test_apply_has_room_profile_only_and_idempotent(self):
        snapshot = catalog()
        expected = copy.deepcopy(snapshot['rooms'][0])
        changes, room_changes, _ = catalog_plan(report(), snapshot)
        api = FakeCatalog(snapshot)
        result = apply_plan(api, changes, room_changes)
        self.assertEqual(result, {'updatedSubjects': 1, 'addedLinks': 1, 'observedRoomProfiles': 1, 'officialSourceRoomProfiles': 0, 'conflictsSkipped': 0})
        stored_room = api.state['rooms'][0]
        self.assertEqual({k: v for k, v in stored_room.items() if k != 'characteristics'}, expected)
        self.assertEqual(set(stored_room['characteristics']), {'status', 'fields', 'profile', 'reason'})
        self.assertEqual(stored_room['characteristics']['fields'], ['profile'])
        self.assertEqual(catalog_plan(report(), api.state)[:2], ([], []))

    def test_apply_conflict_preserves_changes_and_skips_new_characteristics(self):
        snapshot = catalog()
        changes, room_changes, _ = catalog_plan(report(), snapshot)
        snapshot['rooms'][0]['characteristics'] = {'status': 'confirmed'}
        api = FakeCatalog(snapshot, conflict=True)
        result = apply_plan(api, changes, room_changes)
        self.assertEqual(result['conflictsSkipped'], 2)
        self.assertEqual([path for method, path, _ in api.calls if method == 'PUT'], ['/api/catalog/subjects/100'])

    def test_atomic_room_conflict_skipped_after_precheck(self):
        snapshot = catalog()
        _, rooms, _ = catalog_plan(report(), snapshot)
        api = FakeCatalog(snapshot, conflict=True)
        result = apply_plan(api, [], rooms)
        self.assertEqual(result['conflictsSkipped'], 1)
        self.assertEqual(result['observedRoomProfiles'], 0)
        self.assertNotIn('characteristics', api.state['rooms'][0])

    def test_official_source_is_separate_and_has_no_inventory_claim(self):
        snapshot = catalog()
        snapshot['rooms'].append({'name': '1-424', 'id': 301, 'sourceIds': [source_id('1-424')]})
        snapshot['rooms'].append({'name': '25-111', 'id': 302, 'sourceIds': [source_id('25-111')],
                                  'characteristics': {'status': 'confirmed'}})
        _, room_changes, _ = catalog_plan(report(), snapshot)
        self.assertEqual(len(room_changes), 2)
        official = next(x['characteristics'] for x in room_changes if x['room'] == '1-424')
        self.assertEqual((official['status'], official['fields'], official['profile']), ('confirmed', ['profile'], 'ПК'))
        self.assertEqual(official['evidence'][0]['sourceUrl'], 'https://donstu.ru/index1.php')
        self.assertNotIn('computerCount', official)
        self.assertNotIn('equipmentIds', official)

    def test_review_binds_exact_archive_target_revision_and_plan(self):
        proposed = {'snapshot': {'sha256': 'pinned'}, 'policy': {'threshold': 3},
                    'catalog': {'targetUrl': 'http://127.0.0.1:18080', 'publicVersion': {'revision': 1},
                                'changes': [{'subjectId': 5}], 'roomProfiles': []}}
        verify_review(copy.deepcopy(proposed), proposed)
        for key, value in (('targetUrl', 'http://127.0.0.1:38080'), ('publicVersion', {'revision': 2}),
                           ('changes', [{'subjectId': 6}]), ('roomProfiles', [{'roomId': 7}])):
            review = copy.deepcopy(proposed)
            review['catalog'][key] = value
            with self.subTest(key=key), self.assertRaises(ValueError):
                verify_review(review, proposed)
        review = copy.deepcopy(proposed)
        review['snapshot']['sha256'] = 'another'
        with self.assertRaises(ValueError):
            verify_review(review, proposed)

    def test_authorization_origin_is_strict(self):
        for url in ('https://127.0.0.1:38080', 'http://remote.test:38080',
                    'http://127.0.0.1:38080/other', 'http://admin@127.0.0.1:38080',
                    'http://127.0.0.1:38080?foo=bar'):
            with self.subTest(url=url), self.assertRaises(ValueError):
                CatalogApi(url)
        self.assertEqual(CatalogApi('http://127.0.0.1:38080').base, 'http://127.0.0.1:38080')


if __name__ == '__main__':
    unittest.main()
