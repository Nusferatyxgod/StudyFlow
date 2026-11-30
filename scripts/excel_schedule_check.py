"""Integration check for the Excel preview and explicit confirmation."""
import argparse
from base64 import b64decode
from io import BytesIO
import json
import os
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from xml.etree import ElementTree as Xml
from zipfile import ZipFile

MAIN = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
REL = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
PACKAGE = 'http://schemas.openxmlformats.org/package/2006/relationships'


def workbook(bad_end=False, shared=True, mismatch=False):
    headers = ['Дата', 'Начало', 'Конец', 'Группа', 'Подгруппа', 'Дисциплина', 'Вид занятия',
               'Преподаватель', 'Аудитория', 'Код общей пары', 'Номер пары', 'Тип недели', 'Замена']
    lecture = ['07.09.2026', '09:00', '08:30' if bad_end else '10:30', 'ВИ-31', '', 'Базы данных', 'Лекция',
               'Иванова А. В.', '2-301', 'Л-001' if shared else '', 1, 'Верхняя', 'нет']
    rows = [headers, lecture, lecture[:3] + ['ВИ-32'] + lecture[4:],
            [lecture[0], 10.75 / 24, 12.25 / 24, 'ВИ-31', 1, 'Базы данных', 'Практика', '', '', '', 2, '', 'да']]
    if mismatch:
        rows[2][8] = '2-302'
    sheet = Xml.Element(f'{{{MAIN}}}worksheet')
    content = Xml.SubElement(sheet, f'{{{MAIN}}}sheetData')
    for number, values in enumerate(rows, 1):
        row = Xml.SubElement(content, f'{{{MAIN}}}row', r=str(number))
        for col, value in enumerate(values):
            cell = Xml.SubElement(row, f'{{{MAIN}}}c', r=f'{chr(65 + col)}{number}')
            if isinstance(value, str):
                cell.set('t', 'inlineStr')
                string = Xml.SubElement(cell, f'{{{MAIN}}}is')
                Xml.SubElement(string, f'{{{MAIN}}}t').text = value
            else:
                Xml.SubElement(cell, f'{{{MAIN}}}v').text = str(value)
    output = BytesIO()
    with ZipFile(output, 'w') as zip_file:
        zip_file.writestr('xl/workbook.xml', f'<workbook xmlns="{MAIN}" xmlns:r="{REL}"><sheets>'
                          '<sheet name="Расписание" sheetId="1" r:id="rId1"/></sheets></workbook>')
        zip_file.writestr('xl/_rels/workbook.xml.rels', f'<Relationships xmlns="{PACKAGE}">'
                          f'<Relationship Id="rId1" Type="{REL}/worksheet" Target="worksheets/sheet1.xml"/></Relationships>')
        zip_file.writestr('xl/worksheets/sheet1.xml', Xml.tostring(sheet))
    return output.getvalue()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--base', default='http://localhost:8080')
    parser.add_argument('--xlsx', type=Path)
    options = parser.parse_args()

    def call(method, path, data=None, token=None, expected=200, content_type='application/json', raw=False):
        headers = {'Content-Type': content_type}
        if token:
            headers['Authorization'] = 'Bearer ' + token
        if isinstance(data, dict):
            data = json.dumps(data).encode()
        request = Request(options.base + path, data=data, headers=headers, method=method)
        try:
            with urlopen(request, timeout=20) as response:
                status, body = response.status, response.read()
        except HTTPError as error:
            status, body = error.code, error.read()
        assert status == expected, (method, path, status, expected, body[:400])
        return body if raw else json.loads(body) if body else None

    def upload(data, token, expected=200):
        boundary = 'studyflow-excel-check'
        body = (f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="schedule.xlsx"\r\n'
                'Content-Type: application/vnd.openxmlformats-officedocument.spreadsheetml.sheet\r\n\r\n').encode()
        body += data + f'\r\n--{boundary}--\r\n'.encode()
        return call('POST', '/api/planning/imports/excel/preview', body, token, expected,
                    content_type='multipart/form-data; boundary=' + boundary)

    dispatcher = call('POST', '/api/auth/login',
                      {'login': 'dispatcher', 'password': os.environ['DISPATCHER_PASSWORD']})['token']
    student = call('POST', '/api/auth/login',
                   {'login': 'student', 'password': os.environ['STUDENT_PASSWORD']})['token']
    public = call('GET', '/api/public/version')
    invalid = upload(workbook(bad_end=True), dispatcher, 400)
    assert 'Строка 2' in invalid['message'], invalid
    mismatch = upload(workbook(mismatch=True), dispatcher, 400)
    assert 'Строки 2, 3' in mismatch['message'], mismatch
    without_code = upload(workbook(shared=False), dispatcher)
    assert without_code['report']['lessons'] == 3 and not without_code['report']['streamCandidates']
    before_catalog = call('GET', '/api/catalog/snapshot', token=dispatcher)
    source = options.xlsx.read_bytes() if options.xlsx else workbook()
    upload(source, student, 403)
    preview = upload(source, dispatcher)
    assert preview['state'] == 'preview' and preview['metadata']['sourceFormat'] == 'excel-schedule', preview
    assert preview['report']['sourceRows'] == 3 and preview['report']['lessons'] == 2
    assert preview['report']['subgroupRows'] == 1 and preview['report']['replacements'] == 1
    assert not preview['report']['streamCandidates']
    root = '/api/planning/imports/' + preview['id']
    lessons = call('GET', root + '/lessons', token=dispatcher)['lessons']
    assert len(lessons[0]['participants']) == 2 and lessons[0]['sourceIndices'] == [2, 3]
    assert lessons[0]['weekTypeName'] == 'Верхняя' and lessons[1]['weekTypeName'] is None
    assert lessons[1]['participants'][0]['subgroup'] == 1 and not lessons[1]['teacher'] and not lessons[1]['room']
    confirmed = call('POST', root + '/confirm', {'name': 'Проверка Excel', 'version': preview['version'], 'streamKeys': []}, dispatcher)
    assert confirmed['state'] == 'draft'
    assert call('GET', '/api/public/version') == public
    with ZipFile(BytesIO(call('GET', root + '/archive', token=dispatcher, raw=True))) as archive:
        assert archive.read('schedule.xlsx') == source
    catalogs = call('POST', root + '/catalog-files', token=dispatcher)
    assert {entry['name'] for entry in catalogs} == {'groups.json', 'teachers.json', 'rooms.json', 'subjects.json'}
    assert call('GET', '/api/catalog/snapshot', token=dispatcher) == before_catalog
    groups = b64decode(next(entry['content'] for entry in catalogs if entry['name'] == 'groups.json'))
    boundary = 'studyflow-excel-catalog-check'
    data = (f'--{boundary}\r\nContent-Disposition: form-data; name="namespace"\r\n\r\nexcel-check\r\n'
            f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="groups.json"\r\n\r\n').encode()
    data += groups + f'\r\n--{boundary}--\r\n'.encode()
    catalog_plan = call('POST', '/api/catalog/imports/preview', data, dispatcher,
                        content_type='multipart/form-data; boundary=' + boundary)
    assert catalog_plan['conflicts'] == 0 and len(catalog_plan['rows']) == 2
    call('POST', '/api/catalog/imports/' + catalog_plan['id'] + '/confirm', token=dispatcher)
    updated = call('GET', '/api/catalog/snapshot', token=dispatcher)
    imported_groups = [group for group in updated['groups'] if group['name'] in ('ВИ-31', 'ВИ-32')]
    assert len(imported_groups) == 2 and all(group['studentCount'] is None for group in imported_groups)
    print('Excel: validation, explicit shared lesson, source workbook, common catalog and separate draft passed.')


if __name__ == '__main__':
    main()
