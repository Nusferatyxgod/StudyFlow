"""Проверки нормализации на контролируемых примерах без запросов к ДГТУ."""
import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
import dgtu_parser as p


class ParserTests(unittest.TestCase):
    def test_explicit_labels(self):
        name, kind, groups = p.parse_lesson_label('Лек Программирование п/г 1')
        self.assertEqual((name, kind['code'], groups), ('Программирование', 'lecture', ['1']))
        self.assertEqual(p.parse_lesson_label('Программирование (лаб.) п/г 2')[1]['code'], 'laboratory')
        self.assertEqual(p.parse_lesson_label('Программирование п/г 1,2')[2], ['1', '2'])
        self.assertIsNone(p.parse_lesson_label('Программирование')[1]['code'])
        self.assertEqual(p.parse_lesson_label('зчО Программирование')[:2], ('Программирование', {'sourceId': None, 'label': 'зчО', 'code': 'graded_credit'}))
        self.assertEqual(p.parse_lesson_label('зч Программирование')[1]['code'], 'credit')

    def test_bad_date_and_existing_output(self):
        self.assertIsNone(p.normalize_date('2026-99-99'))
        with tempfile.TemporaryDirectory() as tmp:
            marker = Path(tmp)/'keep.txt'; marker.write_text('keep')
            with self.assertRaises(FileExistsError):
                p.Collector(Path(tmp), 1, None).run()
            self.assertEqual(marker.read_text(), 'keep')

    def test_unknown_faculty_and_subset(self):
        body = json.dumps({'data': {'rasp': []}}).encode()
        result = p.FetchResult('https://example.invalid', 200, p.now_moscow(), body, json.loads(body), None)
        groups = {'data': [{'id': 1, 'name': 'Нет', 'facultyID': None, 'yearName': '2026-2027'},
                           {'id': 2, 'name': 'Другая', 'facultyID': None, 'yearName': '2026-2027'}]}
        with tempfile.TemporaryDirectory() as tmp, patch.object(p, 'fetch', return_value=result), patch.object(p, 'TARGET_FACULTIES', {None: ''}):
            collector = p.Collector(Path(tmp), 1, None)
            collector.group_ids = {1}
            result = collector.normalize(groups, None, None, None)
            self.assertEqual(len(result['groups']), 1)
            self.assertIsNone(result['groups'][0]['facultyId'])
            self.assertEqual(result['faculties'], [])
            self.assertEqual(result['counts'][0]['facultyId'], None)

    def test_subgroup_conflict_raw_and_pointers(self):
        rows = [{'код':7, 'дисциплина':'Лек Программирование п/г 1', 'номерПодгруппы':0},
                {'код':7, 'дисциплина':'Лаб Программирование п/г 1', 'номерПодгруппы':2}]
        body = json.dumps({'data':{'rasp':rows}}, ensure_ascii=False).encode()
        result = p.FetchResult('https://example.invalid',200,p.now_moscow(),body,json.loads(body),None)
        with tempfile.TemporaryDirectory() as tmp, patch.object(p, 'fetch', return_value=result):
            c=p.Collector(Path(tmp),1,None)
            data=c.normalize({'data':[{'id':1,'name':'Группа','facultyID':34,'yearName':'2026-2027'}]},None,None,None)
            first, second=data['lessons']
            self.assertEqual(first['participants'][0]['effectiveSubgroupNumber'],'1')
            self.assertEqual(first['participants'][0]['sourceSubgroupNumber'],0)
            self.assertIsNone(second['participants'][0]['effectiveSubgroupNumber'])
            self.assertNotEqual(first['id'],second['id'])
            self.assertEqual((Path(tmp)/'raw/schedules/group-1.json').read_bytes(),body)
            self.assertTrue(any(x['code']=='AMBIGUOUS_SUBGROUP' for x in c.issues))
            datasets={k:data[k] for k in ['faculties','groups','teachers','subjects','rooms','lessons','calendar']}
            first['sourceRefs'][0]['pointer']='/missing'
            c.validate_refs(datasets)
            self.assertTrue(any(x['code']=='BROKEN_JSON_POINTER' for x in c.issues))


if __name__=='__main__':
    unittest.main()
