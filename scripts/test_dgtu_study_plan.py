import json
import sys
import tempfile
import unittest
from unittest.mock import patch
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import dgtu_study_plan as plan
import dgtu_plan_catalog as catalog
import dgtu_plan_catalog_all as all_pages
import dgtu_plan_batch as batch

URL = 'https://edu.donstu.ru/Plans/Plan.aspx?id=55598'
HEADERS = [('2', 'Дисциплина'), ('3', 'РПД'), ('4', 'Всего часов'), ('6', 'Курс'), ('7', 'Семестр'), ('9', 'Контроль'), ('10', 'Лек'), ('12', 'Пр'), ('13', 'Лаб'), ('14', 'КСР'), ('18', 'Приложения к РПД'), ('19', 'Профиль')]


def page(include_optional=True):
    headers = HEADERS if include_optional else [h for h in HEADERS if h[0] not in ('13', '14', '19')]
    header = ''.join(f'<td id="ctl00_MainContent_gvPlanTable_col{n}">{name}</td>' for n, name in headers)
    extra1 = '<td>30</td><td>3</td>' if include_optional else ''
    extra2 = '<td>32</td><td>5</td>' if include_optional else ''
    profile = '<td rowspan="2">Профиль А</td>' if include_optional else ''
    first = f'''<tr id="ctl00_MainContent_gvPlanTable_DXDataRow1"><td class="dxgvIndentCell"></td>
      <td rowspan="2">Предмет<span style="color:white">ловушка</span><span hidden>скрыто</span></td>
      <td rowspan="2"><a href="/rpd?id=1">РПД</a></td><td rowspan="2">144</td><td rowspan="2">3</td>
      <td>5</td><td>Экз</td><td>16</td><td></td>{extra1}<td>Открыть</td>{profile}<td class="dxgvAIC"></td></tr>'''
    second = f'''<tr id="ctl00_MainContent_gvPlanTable_DXDataRow2"><td class="dxgvIndentCell"></td>
      <td>6</td><td>Зач</td><td>15</td><td>0</td>{extra2}<td>Открыть</td><td class="dxgvAIC"></td></tr>'''
    group = '''<tr id="ctl00_MainContent_gvGroups_DXDataRow0"><td><a href="/Dek/Default.aspx?mode=stud&amp;f=group&amp;id=72674">Тест31</a></td><td>3</td><td>2026-2027</td><td>Открыть</td><td class="dxgvAIC"></td></tr>'''
    return ('<html><title>Учебный план</title><table><tr>' + header + '</tr>' + first + second + group + '</table></html>').encode('windows-1251')


class PlanTests(unittest.TestCase):
    def test_merged_cells_sources_and_hour_units(self):
        result = plan.parse_plan(page(), URL)
        self.assertEqual(len(result['rows']), 2)
        first, second = result['rows']
        self.assertEqual(first['source_values']['discipline'], 'Предмет')
        self.assertEqual(second['source_values']['discipline'], 'Предмет')
        self.assertEqual(second['source_values']['profile'], 'Профиль А')
        self.assertIn('discipline', second['inherited_columns'])
        self.assertEqual(first['hours']['lecture_hours']['pairs_at_two_hours'], 8)
        self.assertEqual(first['hours']['lab_hours']['pairs_at_two_hours'], 15)
        self.assertIsNone(first['hours']['practice_hours']['value'])
        self.assertIsNone(second['hours']['lecture_hours']['pairs_at_two_hours'])
        self.assertEqual(second['hours']['lecture_hours']['unconverted_hours'], '1')
        self.assertEqual(second['hours']['practice_hours']['value'], 0)
        self.assertNotIn('pairs_at_two_hours', first['hours']['total_hours'])
        self.assertNotIn('pairs_at_two_hours', first['hours']['ksr_hours'])
        self.assertEqual(result['groups'][0]['source_group_id'], '72674')
        self.assertEqual(result['source']['url'], URL)
        self.assertEqual(result['issues'], [])

    def test_college_columns_remain_distinct(self):
        data = page().decode('windows-1251')
        data = data.replace('<td id="ctl00_MainContent_gvPlanTable_col12">', '<td id="ctl00_MainContent_gvPlanTable_col11">Урок</td><td id="ctl00_MainContent_gvPlanTable_col12">')
        data = data.replace('<td id="ctl00_MainContent_gvPlanTable_col18">', '<td id="ctl00_MainContent_gvPlanTable_col16">Инд. занятия</td><td id="ctl00_MainContent_gvPlanTable_col18">')
        data = data.replace('<td>16</td><td></td><td>30</td><td>3</td><td>Открыть</td>', '<td>16</td><td>12</td><td></td><td>30</td><td>3</td><td>7</td><td>Открыть</td>')
        data = data.replace('<td>15</td><td>0</td><td>32</td><td>5</td><td>Открыть</td>', '<td>15</td><td>14</td><td>0</td><td>32</td><td>5</td><td>9</td><td>Открыть</td>')
        result = plan.parse_plan(data.encode('windows-1251'), URL)
        self.assertEqual(result['rows'][0]['hours']['lesson_hours']['pairs_at_two_hours'], 6)
        self.assertEqual(result['rows'][0]['hours']['individual_hours']['value'], 7)
        self.assertNotIn('pairs_at_two_hours', result['rows'][0]['hours']['individual_hours'])

    def test_session_is_not_renamed_to_semester(self):
        data = page().decode('windows-1251').replace('gvPlanTable_col7">Семестр', 'gvPlanTable_col8">Сессия')
        result = plan.parse_plan(data.encode('windows-1251'), URL)
        self.assertEqual(result['rows'][0]['source_values']['session'], '5')
        self.assertIsNone(result['rows'][0]['source_values']['semester'])

    def test_control_column_is_preserved_separately(self):
        data = page().decode('windows-1251')
        data = data.replace('<td id="ctl00_MainContent_gvPlanTable_col18">', '<td id="ctl00_MainContent_gvPlanTable_col15">Контр.</td><td id="ctl00_MainContent_gvPlanTable_col18">')
        data = data.replace('<td>30</td><td>3</td><td>Открыть</td>', '<td>30</td><td>3</td><td>4</td><td>Открыть</td>')
        data = data.replace('<td>32</td><td>5</td><td>Открыть</td>', '<td>32</td><td>5</td><td>6</td><td>Открыть</td>')
        result = plan.parse_plan(data.encode('windows-1251'), URL)
        self.assertEqual(result['rows'][0]['source_values']['assessment'], 'Экз')
        self.assertEqual(result['rows'][0]['source_values']['control_column'], '4')
        self.assertNotIn('control_column', result['rows'][0]['hours'])

    def test_missing_columns_are_not_zero(self):
        result = plan.parse_plan(page(False), URL)
        self.assertNotIn('lab_hours', result['visible_columns'])
        self.assertIsNone(result['rows'][0]['source_values']['lab_hours'])
        self.assertIsNone(result['rows'][0]['hours']['lab_hours']['value'])
        self.assertIsNone(result['rows'][0]['source_values']['profile'])

    def test_reject_unknown_or_incomplete_layout(self):
        data = page().replace(b'gvPlanTable_col19', b'gvPlanTable_col99')
        with self.assertRaisesRegex(ValueError, 'Неизвестный столбец'):
            plan.parse_plan(data, URL)
        with self.assertRaisesRegex(ValueError, 'Строки учебного плана не найдены'):
            plan.parse_plan('<html>Ошибка</html>'.encode('windows-1251'), URL)

    def test_reject_untrusted_urls_and_invalid_hours(self):
        for url in ['http://edu.donstu.ru/Plans/Plan.aspx?id=1', 'https://evil.test/Plans/Plan.aspx?id=1', 'https://user@edu.donstu.ru/Plans/Plan.aspx?id=1', 'https://edu.donstu.ru/Plans/Plan.aspx?id=0', 'https://edu.donstu.ru/Plans/Plan.aspx?id=1&other=2', 'https://edu.donstu.ru/Plans/Plan.aspx?id=1&other=']:
            with self.subTest(url=url), self.assertRaises(ValueError): plan.validate_url(url)
        for value in ['', 'NaN', '-1', '999999999999999999', 'неизвестно']:
            with self.subTest(value=value): self.assertIsNone(plan.numeric(value))

    def test_catalog_page_is_explicitly_partial(self):
        content = """<html><select name="ctl00$MainContent$cmbYears"><option selected value="2026">2026-2027</option></select>
          <table><tr id="ctl00_MainContent_Grid_DXDataRow0"><td><a href="Plan.aspx?id=55598">План А<span style="color:white">ловушка</span></a></td><td>Программа А</td></tr>
          <tr id="ctl00_MainContent_Grid_DXDataRow1"><td><a href="Plan.aspx?id=55599">План Б</a></td><td>Программа Б</td></tr></table>
          <span>Страница 1 из 79 (Всего элементов: 2352)</span></html>""".encode('windows-1251')
        result = catalog.parse_catalog(content)
        self.assertEqual(result['source']['academic_year'], '2026-2027')
        self.assertEqual((result['source']['page'], result['source']['pages'], result['source']['total']), (1, 79, 2352))
        self.assertEqual([x['plan_id'] for x in result['items']], ['55598', '55599'])
        self.assertEqual(result['items'][0]['name'], 'План А')
        self.assertIn('только одна страница', result['notice'])

    def test_catalog_callback_decodes_without_executing_script(self):
        callback = "3|abc*DX*/({'result':{'stateObject':{'callbackState':'state123'},'html':'<div>строка\\r\\n\\tплан\\-1\\'s</div>'}})".encode('windows-1251')
        validation, state = all_pages.callback_fields(callback)
        self.assertEqual((validation, state), ('abc', 'state123'))
        self.assertEqual(all_pages.callback_html(callback), "<div>строка\r\n\tплан-1's</div>")
        with self.assertRaises(ValueError): all_pages.callback_html(b"'html':'bad\\q'")
        with self.assertRaises(ValueError): all_pages.callback_fields(b'999|short')

    def test_catalog_completeness_requires_all_unique_items(self):
        source = {'url': catalog.CATALOG_URL, 'academic_year': '2026-2027', 'pages': 2, 'total': 2}
        def sample(number, plan_id):
            return {'source': {**source, 'page': number}, 'items': [{'plan_id': plan_id, 'url': URL.replace('55598', plan_id)}]}
        first, second = sample(1, '55598'), sample(2, '55599')
        self.assertFalse(all_pages.aggregate({'source': source}, [first])['source']['complete'])
        self.assertTrue(all_pages.aggregate({'source': source}, [first, second])['source']['complete'])
        duplicate = all_pages.aggregate({'source': source}, [first, sample(2, '55598')])
        self.assertFalse(duplicate['source']['complete'])
        self.assertEqual(duplicate['duplicates'][0]['plan_id'], '55598')

    def test_batch_resumes_preserves_originals_and_checks_hashes(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            catalog_file = root / 'catalog.json'
            listing = {'schema': 'studyflow-dgtu-plan-catalog-page-0.1', 'source': {'page': 1, 'pages': 79, 'total': 2352},
                       'items': [{'plan_id': '55598', 'url': URL}, {'plan_id': '55599', 'url': URL.replace('55598', '55599')}]}
            catalog_file.write_text(json.dumps(listing), encoding='utf-8')
            output = root / 'batch'
            with patch.object(batch, 'fetch_plan', return_value=page()) as fetch, patch.object(batch.time, 'sleep'):
                first = batch.collect(catalog_file, output, 1, 1)
                self.assertEqual(fetch.call_count, 1)
                self.assertEqual(first['plans']['55598']['status'], 'ok')
                batch.collect(catalog_file, output, 1, 1, resume=True)
                self.assertEqual(fetch.call_count, 2)
                batch.collect(catalog_file, output, 1, 1, resume=True)
                self.assertEqual(fetch.call_count, 2)
            index = json.loads((output / 'group-index.json').read_text(encoding='utf-8'))
            self.assertEqual({x['plan_id'] for x in index['groups']['72674']}, {'55598', '55599'})
            self.assertNotIn('profile', index['groups']['72674'][0])
            original = (output / 'raw/55598.html').read_bytes()
            (output / 'raw/55598.html').write_bytes(b'changed')
            with self.assertRaisesRegex(ValueError, 'SHA-256'):
                batch.collect(catalog_file, output, 1, 1, resume=True)
            self.assertEqual((output / 'raw/55598.html').read_bytes(), b'changed')
            self.assertNotEqual(original, b'changed')
            with self.assertRaises(FileExistsError): batch.collect(catalog_file, output, 1, 1)

    def test_seed_uses_verified_sources_without_refetching(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            old_catalog = root / 'old.json'; new_catalog = root / 'new.json'
            source = {'academic_year': '2026-2027', 'page': 1, 'pages': 2, 'total': 2}
            old = {'schema': 'studyflow-dgtu-plan-catalog-page-0.1', 'source': source, 'items': [{'plan_id': '55598', 'url': URL}]}
            new = {'schema': 'studyflow-dgtu-plan-catalog-index-0.1', 'source': source, 'items': old['items'] + [{'plan_id': '55599', 'url': URL.replace('55598', '55599')}]}
            old_catalog.write_text(json.dumps(old), encoding='utf-8'); new_catalog.write_text(json.dumps(new), encoding='utf-8')
            with patch.object(batch, 'fetch_plan', return_value=page()) as fetch, patch.object(batch.time, 'sleep'):
                batch.collect(old_catalog, root / 'old', 1, 1)
                result = batch.collect(new_catalog, root / 'new', 1, 1, seed=root / 'old')
                self.assertEqual(fetch.call_count, 2)
                self.assertEqual(set(result['plans']), {'55598', '55599'})
            self.assertEqual((root / 'old/raw/55598.html').read_bytes(), (root / 'new/raw/55598.html').read_bytes())
            self.assertIn('seed_manifest_sha256', result)

    def test_failed_parse_retains_raw_source(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary); catalog_file = root / 'catalog.json'
            catalog_file.write_text(json.dumps({'schema': 'studyflow-dgtu-plan-catalog-page-0.1', 'source': {}, 'items': [{'plan_id': '55598', 'url': URL}]}), encoding='utf-8')
            broken = b'<html>invalid</html>'
            with patch.object(batch, 'fetch_plan', return_value=broken):
                result = batch.collect(catalog_file, root / 'batch', 1, 1)
            self.assertEqual(result['plans']['55598']['status'], 'error')
            self.assertEqual((root / 'batch/raw/55598.html').read_bytes(), broken)
            self.assertFalse((root / 'batch/plans/55598.json').exists())

    def test_nonfinite_delays_are_rejected(self):
        with self.assertRaises(ValueError): batch.collect(Path('not-used'), Path('not-used'), 1, float('nan'))
        with self.assertRaises(ValueError): all_pages.collect(Path('not-used'), 1, float('inf'))

    def test_output_is_json_serializable(self):
        result = plan.parse_plan(page(), URL)
        self.assertEqual(json.loads(json.dumps(result, ensure_ascii=False))['rows'][0]['source_values']['discipline'], 'Предмет')


if __name__ == '__main__':
    unittest.main()
