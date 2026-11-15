"""Читает публичную страницу учебного плана ДГТУ без изменения StudyFlow.

Сохраняет исходные ячейки и объединения строк; не назначает профили группам.
Пустая ячейка означает неизвестное значение, а не ноль.
"""
import argparse
from datetime import datetime, timezone
from decimal import Decimal, InvalidOperation
import hashlib
from html.parser import HTMLParser
import json
from pathlib import Path
import re
import urllib.parse
import urllib.request

COLUMNS = ('discipline', 'rpd', 'total_hours', 'course', 'semester', 'session', 'assessment', 'control_column',
           'lecture_hours', 'lesson_hours', 'practice_hours', 'lab_hours', 'ksr_hours', 'individual_hours', 'rpd_appendix', 'profile')
HOUR_COLUMNS = ('total_hours', 'lecture_hours', 'lesson_hours', 'practice_hours', 'lab_hours', 'ksr_hours', 'individual_hours')
SCHEDULED_HOURS = ('lecture_hours', 'lesson_hours', 'practice_hours', 'lab_hours')
HEADER_IDS = {
    '2': ('discipline', 'Дисциплина'), '3': ('rpd', 'РПД'), '4': ('total_hours', 'Всего часов'),
    '6': ('course', 'Курс'), '7': ('semester', 'Семестр'), '8': ('session', 'Сессия'), '9': ('assessment', 'Контроль'),
    '10': ('lecture_hours', 'Лек'), '11': ('lesson_hours', 'Урок'), '12': ('practice_hours', 'Пр'), '13': ('lab_hours', 'Лаб'),
    '14': ('ksr_hours', 'КСР'), '15': ('control_column', 'Контр.'), '16': ('individual_hours', 'Инд. занятия'), '18': ('rpd_appendix', 'Приложения к РПД'), '19': ('profile', 'Профиль'),
}
VOID = {'area', 'base', 'br', 'col', 'embed', 'hr', 'img', 'input', 'link', 'meta', 'param', 'source', 'track', 'wbr'}


def validate_url(url):
    parsed = urllib.parse.urlsplit(url)
    query = urllib.parse.parse_qs(parsed.query, keep_blank_values=True)
    ids = query.get('id', [])
    if parsed.scheme != 'https' or parsed.hostname != 'edu.donstu.ru' or parsed.port not in (None, 443) or parsed.username or parsed.password or parsed.fragment or parsed.path.lower() != '/plans/plan.aspx' or set(query) != {'id'} or len(ids) != 1 or not ids[0].isdigit() or len(ids[0]) > 12 or int(ids[0]) == 0:
        raise ValueError('Нужна ссылка https://edu.donstu.ru/Plans/Plan.aspx?id=…')
    return ids[0]


def invisible(attrs):
    attrs = dict(attrs)
    style = attrs.get('style', '').lower()
    return ('hidden' in attrs or attrs.get('aria-hidden', '').lower() == 'true' or
            bool(re.search(r'(?:^|;)\s*(?:display\s*:\s*none|visibility\s*:\s*hidden|color\s*:\s*(?:white|#fff(?:fff)?)(?:\s*;|\s*$))', style)))


class PlanParser(HTMLParser):
    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.hidden = []
        self.row = None
        self.cell = None
        self.row_depth = 0
        self.rows = []
        self.groups = []
        self.title = []
        self.in_title = False
        self.header = None
        self.header_depth = 0
        self.headers = []

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        hidden = bool(self.hidden and self.hidden[-1][1]) or tag in ('script', 'style') or invisible(attrs)
        if tag not in VOID:
            self.hidden.append((tag, hidden))
        if hidden:
            return
        if tag == 'title':
            self.in_title = True
        if tag == 'td' and self.header is not None:
            self.header_depth += 1
        elif tag == 'td' and re.fullmatch(r'ctl00_MainContent_gvPlanTable_col\d+', attrs.get('id', '')):
            self.header = {'id': attrs['id'], 'text': []}; self.header_depth = 1
        if tag == 'tr':
            if self.row is not None:
                self.row_depth += 1
            elif 'gvPlanTable_DXDataRow' in attrs.get('id', ''):
                self.row = {'type': 'plan', 'id': attrs['id'], 'cells': []}; self.row_depth = 1
            elif 'gvGroups_DXDataRow' in attrs.get('id', ''):
                self.row = {'type': 'group', 'id': attrs['id'], 'cells': []}; self.row_depth = 1
            elif 'gvPlanTable_DXGroupRow' in attrs.get('id', ''):
                self.row = {'type': 'block', 'id': attrs['id'], 'cells': []}; self.row_depth = 1
        elif tag in ('td', 'th') and self.row is not None and self.row_depth == 1 and self.cell is None:
            self.cell = {'text': [], 'links': [], 'rowspan': attrs.get('rowspan', '1'),
                         'colspan': attrs.get('colspan', '1'), 'class': attrs.get('class', '')}
        elif tag == 'a' and self.cell is not None and attrs.get('href'):
            self.cell['links'].append(urllib.parse.urljoin('https://edu.donstu.ru/', attrs['href']))

    def handle_startendtag(self, tag, attrs):
        self.handle_starttag(tag, attrs)
        if tag not in VOID:
            self.handle_endtag(tag)

    def handle_data(self, data):
        if self.hidden and self.hidden[-1][1]:
            return
        if self.in_title:
            self.title.append(data)
        if self.header is not None:
            self.header['text'].append(data)
        if self.cell is not None:
            self.cell['text'].append(data)

    def handle_endtag(self, tag):
        hidden = bool(self.hidden and self.hidden[-1][1])
        if not hidden:
            if tag == 'td' and self.header is not None:
                self.header_depth -= 1
                if self.header_depth == 0:
                    self.header['text'] = ' '.join(''.join(self.header['text']).split())
                    self.headers.append(self.header); self.header = None
            if tag == 'title':
                self.in_title = False
            elif tag in ('td', 'th') and self.row is not None and self.row_depth == 1 and self.cell is not None:
                self.cell['text'] = ' '.join(''.join(self.cell['text']).split())
                self.row['cells'].append(self.cell); self.cell = None
            elif tag == 'tr' and self.row is not None:
                self.row_depth -= 1
                if self.row_depth == 0:
                    if self.row['type'] == 'group': self.groups.append(self.row)
                    else: self.rows.append(self.row)
                    self.row = None; self.cell = None
        for index in range(len(self.hidden) - 1, -1, -1):
            if self.hidden[index][0] == tag:
                del self.hidden[index:]
                break


def numeric(text):
    if not text or len(text) > 32:
        return None
    try:
        value = Decimal(text.replace(',', '.').replace('\u00a0', '').replace(' ', ''))
    except InvalidOperation:
        return None
    if not value.is_finite() or value < 0 or value > 1000000:
        return None
    return int(value) if value == value.to_integral_value() else str(value)


def parse_plan(data, source_url, encoding='windows-1251'):
    plan_id = validate_url(source_url)
    parser = PlanParser()
    parser.feed(data.decode(encoding, errors='strict'))
    if not parser.rows or not any(r['type'] == 'plan' for r in parser.rows):
        raise ValueError('Строки учебного плана не найдены: формат страницы мог измениться.')
    columns = []
    for header in parser.headers:
        code = header['id'].rsplit('col', 1)[-1]
        if code not in HEADER_IDS or HEADER_IDS[code][1] != header['text']:
            raise ValueError(f"Неизвестный столбец {header['id']}: {header['text']}. Проверьте формат страницы.")
        columns.append(HEADER_IDS[code][0])
    if len(columns) != len(set(columns)) or not {'discipline', 'course'}.issubset(columns) or not {'semester', 'session'}.intersection(columns):
        raise ValueError('Не удалось однозначно определить столбцы учебного плана.')
    active = {}
    rows, issues = [], []
    block = None
    for row in parser.rows:
        if row['type'] == 'block':
            if active:
                issues.append({'rowId': row['id'], 'message': 'Объединённые ячейки пересекли границу раздела; требуется проверка.'})
                active = {}
            block = ' '.join(c['text'] for c in row['cells'] if c['text']) or None
            continue
        slots = {i: cell for i, (remaining, cell) in active.items()}
        inherited = set(slots)
        following = {i: (remaining - 1, cell) for i, (remaining, cell) in active.items() if remaining > 1}
        cursor = 0
        for cell in row['cells']:
            if 'dxgvIndentCell' in cell['class'] or 'dxgvAIC' in cell['class']:
                continue
            try:
                rowspan, colspan = int(cell['rowspan']), int(cell['colspan'])
            except ValueError as exc:
                raise ValueError(f"Некорректное объединение ячеек в {row['id']}.") from exc
            if not 1 <= rowspan <= 1000 or not 1 <= colspan <= len(columns):
                raise ValueError(f"Недопустимое объединение ячеек в {row['id']}.")
            for _ in range(colspan):
                while cursor in slots: cursor += 1
                if cursor >= len(columns):
                    raise ValueError(f"Неожиданное число столбцов в {row['id']}; сохраните источник и проверьте формат.")
                slots[cursor] = cell
                if rowspan > 1: following[cursor] = (rowspan - 1, cell)
                cursor += 1
        active = following
        if set(slots) != set(range(len(columns))):
            raise ValueError(f"Неполная строка {row['id']}; сохраните источник и проверьте формат.")
        values = {name: None for name in COLUMNS}
        values.update({name: slots[i]['text'] for i, name in enumerate(columns)})
        hours = {}
        for name in HOUR_COLUMNS:
            source = values[name]
            amount = numeric(source)
            if source and amount is None:
                issues.append({'rowId': row['id'], 'field': name, 'source': source, 'message': 'Часы не распознаны; сохранено исходное значение.'})
            entry = {'source': source, 'value': amount}
            if name in SCHEDULED_HOURS:
                number = Decimal(str(amount)) if amount is not None else None
                entry['pairs_at_two_hours'] = int(number / 2) if number is not None and number % 2 == 0 else None
                entry['unconverted_hours'] = str(number % 2) if number is not None and number % 2 != 0 else None
            hours[name] = entry
        rows.append({'source_row_id': row['id'], 'block': block, 'source_values': values,
                     'inherited_columns': [columns[i] for i in sorted(inherited)],
                     'source_cells': row['cells'], 'hours': hours,
                     'rpd_links': slots[columns.index('rpd')]['links'] if 'rpd' in columns else [],
                     'appendix_links': slots[columns.index('rpd_appendix')]['links'] if 'rpd_appendix' in columns else []})
    groups = []
    for row in parser.groups:
        cells = [c for c in row['cells'] if 'dxgvAIC' not in c['class'] and 'dxgvIndentCell' not in c['class']]
        if len(cells) < 3:
            issues.append({'rowId': row['id'], 'message': 'Не удалось прочитать все поля группы.', 'source_cells': cells})
            continue
        links = [link for cell in cells for link in cell['links']]
        ids = []
        for link in links:
            parsed = urllib.parse.urlsplit(link)
            query = urllib.parse.parse_qs(parsed.query)
            if parsed.hostname == 'edu.donstu.ru' and parsed.path.lower() == '/dek/default.aspx' and query.get('f') == ['group'] and query.get('id', [''])[0].isdigit():
                ids.append(query['id'][0])
        groups.append({'source_row_id': row['id'], 'name': cells[0]['text'], 'course': cells[1]['text'],
                       'academic_year': cells[2]['text'], 'source_group_id': ids[0] if len(set(ids)) == 1 else None,
                       'source_cells': cells, 'links': links})
    if active:
        issues.append({'message': 'В конце страницы осталось незавершённое объединение ячеек.'})
    return {'schema': 'studyflow-dgtu-plan-observation-0.1',
            'source': {'url': source_url, 'plan_id': plan_id, 'sha256': hashlib.sha256(data).hexdigest(), 'encoding': encoding,
                       'title': ' '.join(''.join(parser.title).split())},
            'interpretation': {'hours_per_pair': 2, 'pairs_apply_only_to': list(SCHEDULED_HOURS),
                               'notice': 'Наблюдение публичной страницы, не подтверждение актуальности или принадлежности профиля конкретной группе. Пустые часы не считаются нулём. Всего часов, КСР и индивидуальные занятия не переводятся автоматически в пары.'},
            'visible_columns': columns, 'groups': groups, 'rows': rows, 'issues': issues}


class PlanRedirect(urllib.request.HTTPRedirectHandler):
    def __init__(self, expected_id):
        self.expected_id = expected_id
        super().__init__()

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        if validate_url(newurl) != self.expected_id:
            raise ValueError('Перенаправление ведёт на другой учебный план.')
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def fetch_plan(url):
    plan_id = validate_url(url)
    request = urllib.request.Request(url, headers={'User-Agent': 'StudyFlow-plan-reader/0.1 (public educational plan)'})
    with urllib.request.build_opener(PlanRedirect(plan_id)).open(request, timeout=30) as response:
        if validate_url(response.geturl()) != plan_id:
            raise ValueError('Получен другой учебный план.')
        data = response.read(12 * 1024 * 1024 + 1)
    if len(data) > 12 * 1024 * 1024:
        raise ValueError('Страница превышает 12 МиБ.')
    return data


def main():
    parser = argparse.ArgumentParser(description='Сохранить наблюдение публичного учебного плана ДГТУ; исходные данные не изменяются.')
    parser.add_argument('--url', required=True, help='Ссылка на конкретный план ДГТУ')
    parser.add_argument('--html', type=Path, help='Ранее сохранённая исходная страница; без аргумента выполняется один запрос')
    parser.add_argument('--raw-out', type=Path, help='Новое имя для сохранения исходных байтов')
    parser.add_argument('--out', required=True, type=Path, help='Новое имя JSON-отчёта')
    args = parser.parse_args()
    validate_url(args.url)
    if args.out.exists() or args.raw_out and args.raw_out.exists():
        raise SystemExit('Выходной файл уже существует; выберите новое имя.')
    if args.html:
        data = args.html.read_bytes()
    else:
        data = fetch_plan(args.url)
    if len(data) > 12 * 1024 * 1024:
        raise SystemExit('Страница превышает 12 МиБ.')
    if args.raw_out:
        args.raw_out.parent.mkdir(parents=True, exist_ok=True)
        with args.raw_out.open('xb') as output: output.write(data)
    result = parse_plan(data, args.url)
    result['source']['processed_at_utc'] = datetime.now(timezone.utc).isoformat()
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with args.out.open('x', encoding='utf-8') as output: json.dump(result, output, ensure_ascii=False, indent=2)
    print(f"Прочитано строк: {len(result['rows'])}; групп: {len(result['groups'])}; замечаний: {len(result['issues'])}.")
    print('Файл:', args.out)


if __name__ == '__main__':
    main()
