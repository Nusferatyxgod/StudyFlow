"""Сохраняет ссылки с одной видимой страницы каталога планов ДГТУ.

Список частичный: страница каталога не доказывает отсутствие остальных планов.
"""
import argparse
from datetime import datetime, timezone
from html.parser import HTMLParser
import hashlib
import json
from pathlib import Path
import re
import urllib.parse
import urllib.request

from dgtu_study_plan import VOID, invisible, validate_url

CATALOG_URL = 'https://edu.donstu.ru/Plans/'


class CatalogParser(HTMLParser):
    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.hidden = []
        self.row = None
        self.row_depth = 0
        self.cell = None
        self.links = []
        self.text = []
        self.years = False
        self.option = None
        self.selected_year = None

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        hidden = bool(self.hidden and self.hidden[-1][1]) or tag in ('script', 'style') or invisible(attrs)
        if tag not in VOID: self.hidden.append((tag, hidden))
        if hidden: return
        if tag == 'select' and attrs.get('name') == 'ctl00$MainContent$cmbYears': self.years = True
        if tag == 'option' and self.years: self.option = {'selected': 'selected' in attrs, 'value': attrs.get('value'), 'text': []}
        if tag == 'tr':
            if self.row is not None: self.row_depth += 1
            elif re.fullmatch(r'ctl00_MainContent_Grid_DXDataRow\d+', attrs.get('id', '')):
                self.row = {'source_row_id': attrs['id'], 'cells': []}; self.row_depth = 1
        elif tag == 'td' and self.row is not None and self.row_depth == 1 and self.cell is None:
            self.cell = {'text': [], 'links': []}
        elif tag == 'a' and self.cell is not None and attrs.get('href'):
            self.cell['links'].append(urllib.parse.urljoin(CATALOG_URL, attrs['href']))

    def handle_data(self, data):
        if self.hidden and self.hidden[-1][1]: return
        self.text.append(data)
        if self.cell is not None: self.cell['text'].append(data)
        if self.option is not None: self.option['text'].append(data)

    def handle_endtag(self, tag):
        hidden = bool(self.hidden and self.hidden[-1][1])
        if not hidden:
            if tag == 'option' and self.option is not None:
                if self.option['selected']: self.selected_year = ' '.join(''.join(self.option['text']).split())
                self.option = None
            if tag == 'select': self.years = False
            if tag == 'td' and self.row is not None and self.row_depth == 1 and self.cell is not None:
                self.cell['text'] = ' '.join(''.join(self.cell['text']).split())
                self.row['cells'].append(self.cell); self.cell = None
            elif tag == 'tr' and self.row is not None:
                self.row_depth -= 1
                if self.row_depth == 0:
                    self.links.append(self.row); self.row = None; self.cell = None
        for index in range(len(self.hidden) - 1, -1, -1):
            if self.hidden[index][0] == tag:
                del self.hidden[index:]
                break


def parse_catalog(data, initial_year=None, fragment=None):
    parser = CatalogParser(); parser.feed(fragment if fragment is not None else data.decode('windows-1251', errors='strict'))
    items = []
    for row in parser.links:
        found = []
        for cell in row['cells']:
            for link in cell['links']:
                try: plan_id = validate_url(link)
                except ValueError: continue
                found.append((plan_id, link, cell['text']))
        if len(found) != 1 or len(row['cells']) < 2:
            raise ValueError(f"Не удалось однозначно прочитать ссылку в {row['source_row_id']}.")
        plan_id, url, name = found[0]
        items.append({'plan_id': plan_id, 'url': url, 'name': name, 'program': row['cells'][1]['text'], 'source_row_id': row['source_row_id']})
    if not items or len({x['plan_id'] for x in items}) != len(items):
        raise ValueError('Список пуст или содержит неоднозначные идентификаторы планов.')
    text = ' '.join(' '.join(parser.text).split())
    match = re.search(r'Страница\s+(\d+)\s+из\s+(\d+)\s*\(Всего элементов:\s*(\d+)\)', text)
    year = parser.selected_year or initial_year
    if not match or not year:
        raise ValueError('Не удалось определить страницу и учебный год каталога.')
    page, pages, total = map(int, match.groups())
    return {'schema': 'studyflow-dgtu-plan-catalog-page-0.1', 'source': {'url': CATALOG_URL, 'sha256': hashlib.sha256(data).hexdigest(),
            'academic_year': year, 'page': page, 'pages': pages, 'total': total}, 'items': items,
            'notice': 'Это только одна страница каталога; отсутствие плана в ней не означает его отсутствия в каталоге.'}


def main():
    parser = argparse.ArgumentParser(description='Считать одну страницу публичного каталога учебных планов ДГТУ.')
    parser.add_argument('--html', type=Path, help='Локальная страница; без аргумента запрашивается первая страница')
    parser.add_argument('--raw-out', type=Path, help='Новое имя для исходной HTML-страницы')
    parser.add_argument('--out', type=Path, required=True, help='Новое имя JSON-отчёта')
    args = parser.parse_args()
    if args.out.exists() or args.raw_out and args.raw_out.exists(): raise SystemExit('Выходной файл уже существует.')
    if args.html: data = args.html.read_bytes()
    else:
        request = urllib.request.Request(CATALOG_URL, headers={'User-Agent': 'StudyFlow-plan-reader/0.1 (public educational plan)'})
        with urllib.request.urlopen(request, timeout=30) as response:
            if response.geturl() != CATALOG_URL: raise ValueError('Адрес каталога изменился; проверьте перенаправление.')
            data = response.read(12 * 1024 * 1024 + 1)
    if len(data) > 12 * 1024 * 1024: raise ValueError('Страница превышает 12 МиБ.')
    if args.raw_out:
        args.raw_out.parent.mkdir(parents=True, exist_ok=True)
        with args.raw_out.open('xb') as out: out.write(data)
    result = parse_catalog(data); result['source']['processed_at_utc'] = datetime.now(timezone.utc).isoformat()
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with args.out.open('x', encoding='utf-8') as out: json.dump(result, out, ensure_ascii=False, indent=2)
    print(f"Страница {result['source']['page']} из {result['source']['pages']}; сохранено планов: {len(result['items'])} из {result['source']['total']} в каталоге.")


if __name__ == '__main__': main()
