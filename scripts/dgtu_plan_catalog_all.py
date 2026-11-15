"""Собирает страницы публичного каталога планов ДГТУ последовательно.

Используется штатный переход каталога; результаты не меняют БД и не публикуются.
"""
import argparse
from datetime import datetime, timezone
from html.parser import HTMLParser
import hashlib
import html
import http.cookiejar
import json
import math
from pathlib import Path
import re
import time
import urllib.parse
import urllib.request

from dgtu_plan_batch import save_atomic
from dgtu_plan_catalog import CATALOG_URL, parse_catalog

MAX_BYTES = 12 * 1024 * 1024


class FormFields(HTMLParser):
    def __init__(self): super().__init__(); self.values = {}
    def handle_starttag(self, tag, attrs):
        values = dict(attrs)
        if tag == 'input' and values.get('name') in ('__VIEWSTATE', '__VIEWSTATEGENERATOR', '__EVENTVALIDATION'):
            self.values[values['name']] = values.get('value', '')


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl): return None


def initial_fields(data):
    text = data.decode('windows-1251', errors='strict')
    form = FormFields(); form.feed(text)
    if set(form.values) != {'__VIEWSTATE', '__VIEWSTATEGENERATOR', '__EVENTVALIDATION'}:
        raise ValueError('Не найдены поля формы каталога; формат мог измениться.')
    marker = "ASPxClientGridView,'ctl00_MainContent_Grid'"
    if marker not in text: raise ValueError('Не найдена таблица каталога.')
    match = re.search(r"'callbackState':'([^']+)'", text[text.index(marker):])
    if not match: raise ValueError('Не найдено состояние таблицы каталога.')
    return form.values, match.group(1)


def callback_fields(data):
    text = data.decode('windows-1251', errors='strict')
    prefix = re.match(r'^(\d+)\|', text)
    if not prefix: raise ValueError('Неподдерживаемый ответ страницы каталога.')
    size = int(prefix.group(1))
    if size <= 0 or size > 100000 or prefix.end() + size > len(text): raise ValueError('Некорректное состояние ответа каталога.')
    validation = text[prefix.end():prefix.end() + size]
    matches = re.findall(r"'callbackState':'([^']+)'", text)
    if len(matches) != 1: raise ValueError('Не удалось однозначно прочитать состояние следующей страницы.')
    return validation, matches[0]


def callback_html(data):
    # HTML находится внутри строкового литерала ответа DevExpress. Никакой JS не выполняется.
    text = data.decode('windows-1251', errors='strict')
    marker = "'html':'"
    start = text.find(marker)
    if start < 0 or text.find(marker, start + len(marker)) >= 0:
        raise ValueError('Не найден однозначный HTML-фрагмент ответа каталога.')
    pos = start + len(marker)
    result = []
    escapes = {'n': '\n', 'r': '\r', 't': '\t', 'b': '\b', 'f': '\f', '\\': '\\', "'": "'", '"': '"', '/': '/'}
    while pos < len(text):
        char = text[pos]; pos += 1
        if char == "'": return ''.join(result)
        if char != '\\': result.append(char); continue
        if pos >= len(text): break
        escaped = text[pos]; pos += 1
        if escaped in escapes: result.append(escapes[escaped]); continue
        if escaped in ('u', 'x'):
            length = 4 if escaped == 'u' else 2
            digits = text[pos:pos + length]
            if len(digits) != length or not re.fullmatch(r'[0-9a-fA-F]+', digits):
                raise ValueError('Некорректная экранированная последовательность в ответе каталога.')
            result.append(chr(int(digits, 16))); pos += length; continue
        if not escaped.isalnum() and not escaped.isspace():
            result.append(escaped); continue
        raise ValueError('Неизвестная экранированная последовательность в ответе каталога.')
    raise ValueError('Не завершён HTML-фрагмент ответа каталога.')


def post_fields(hidden, state, year):
    grid = html.escape(json.dumps({'keys': [], 'callbackState': state, 'groupLevelState': {}, 'selection': '', 'toolbar': None, 'contextMenu': None}, separators=(',', ':')), quote=True)
    return {**hidden, '__EVENTTARGET': '', '__EVENTARGUMENT': '', '__LASTFOCUS': '',
            'ctl00$MainContent$cmbYears': year, 'ctl00$MainContent$cmbFacultets': '0',
            'ctl00$MainContent$Grid': grid, 'ctl00$MainContent$Grid$DXSE$State': '{&quot;rawValue&quot;:&quot;&quot;}',
            'ctl00$MainContent$Grid$DXSE': 'Введите текст для поиска...', '__CALLBACKID': 'ctl00$MainContent$Grid',
            '__CALLBACKPARAM': 'c0:KV|2;[];GB|20;12|PAGERONCLICK3|PBN;'}


def signature(page):
    return hashlib.sha256(json.dumps({'source': {k: page['source'][k] for k in ('academic_year', 'page', 'pages', 'total')}, 'items': page['items']}, ensure_ascii=False, sort_keys=True).encode()).hexdigest()


def aggregate(manifest, pages):
    items, seen, duplicates = [], {}, []
    for page in pages:
        for item in page['items']:
            if item['plan_id'] in seen:
                duplicates.append({'plan_id': item['plan_id'], 'first_page': seen[item['plan_id']], 'again_page': page['source']['page']})
            else:
                seen[item['plan_id']] = page['source']['page']; items.append(item)
    source = dict(manifest['source'])
    source.update({'pages_collected': len(pages), 'plans_collected': len(items),
                   'complete': len(pages) == source['pages'] and len(items) == source['total'] and not duplicates})
    return {'schema': 'studyflow-dgtu-plan-catalog-index-0.1', 'source': source, 'items': items, 'duplicates': duplicates,
            'notice': 'Индекс охватывает только прочитанные страницы каталога указанного учебного года; он не подтверждает принадлежность профиля группе.'}


def collect(output, max_pages=100, delay=1.0, resume=False):
    if not 1 <= max_pages <= 200 or not math.isfinite(delay) or delay < 1: raise ValueError('Допустимо 1–200 страниц и задержка не менее секунды.')
    output = Path(output); manifest_path = output / 'manifest.json'
    if resume:
        if not manifest_path.is_file(): raise ValueError('Не найден журнал сбора каталога.')
        manifest = json.loads(manifest_path.read_text(encoding='utf-8'))
        if manifest.get('schema') != 'studyflow-dgtu-plan-catalog-pages-0.1': raise ValueError('Неизвестный формат журнала.')
    else:
        output.mkdir(parents=True, exist_ok=False); (output / 'raw').mkdir(); (output / 'pages').mkdir()
        manifest = {'schema': 'studyflow-dgtu-plan-catalog-pages-0.1', 'created_at_utc': datetime.now(timezone.utc).isoformat(), 'source': None, 'pages': {}}
        save_atomic(manifest_path, manifest)
    opener = urllib.request.build_opener(NoRedirect(), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    last_request = None
    def fetch(data=None):
        nonlocal last_request
        if last_request is not None: time.sleep(max(0, delay - (time.monotonic() - last_request)))
        headers = {'User-Agent': 'StudyFlow-plan-reader/0.1 (public educational plan)'}
        if data is not None: headers.update({'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8', 'Referer': CATALOG_URL})
        req = urllib.request.Request(CATALOG_URL, data=data, headers=headers, method='GET' if data is None else 'POST')
        last_request = time.monotonic()
        with opener.open(req, timeout=30) as response:
            if response.geturl() != CATALOG_URL: raise ValueError('Адрес каталога изменился.')
            body = response.read(MAX_BYTES + 1)
        if len(body) > MAX_BYTES: raise ValueError('Ответ каталога превышает 12 МиБ.')
        return body
    body = fetch()
    first = parse_catalog(body)
    source = first['source']
    if source['page'] != 1: raise ValueError('Первая страница каталога не найдена.')
    base = {k: source[k] for k in ('url', 'academic_year', 'pages', 'total')}
    if manifest['source'] is not None and manifest['source'] != base: raise ValueError('Каталог изменился; создайте новый набор.')
    manifest['source'] = base; save_atomic(manifest_path, manifest)
    hidden, state = initial_fields(body)
    pages = []
    for number in range(1, min(source['pages'], max_pages) + 1):
        if number > 1:
            body = fetch(urllib.parse.urlencode(post_fields(hidden, state, source['academic_year'])).encode('utf-8'))
            hidden['__EVENTVALIDATION'], state = callback_fields(body)
        try:
            fragment = callback_html(body) if number > 1 else None
            parsed = parse_catalog(body, source['academic_year'], fragment)
        except (ValueError, UnicodeError) as error:
            failures = output / 'failures'; failures.mkdir(exist_ok=True)
            suffix = datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%S%fZ')
            failed = failures / f'page-{number:03}-{suffix}.bin'
            with failed.open('xb') as file: file.write(body)
            raise ValueError(f'Не удалось разобрать страницу {number}; ответ сохранён в {failed}.') from error
        actual = parsed['source']
        if actual['page'] != number or any(actual[k] != base[k] for k in ('url', 'academic_year', 'pages', 'total')):
            raise ValueError(f'Содержимое страницы {number} изменилось или не соответствует каталогу; исходники сохранены.')
        raw = output / 'raw' / f'page-{number:03}.html'
        page_file = output / 'pages' / f'page-{number:03}.json'
        expected = signature(parsed)
        previous = manifest['pages'].get(str(number))
        if previous:
            if previous['signature'] != expected or not raw.is_file() or hashlib.sha256(raw.read_bytes()).hexdigest() != previous['raw_sha256'] or not page_file.is_file() or hashlib.sha256(page_file.read_bytes()).hexdigest() != previous['page_sha256']:
                raise ValueError(f'Страница {number} изменилась или повреждена; существующие файлы не перезаписаны.')
            parsed = json.loads(page_file.read_text(encoding='utf-8'))
        else:
            if raw.exists() or page_file.exists(): raise ValueError(f'Неполная запись страницы {number}; существующие файлы не перезаписаны.')
            with raw.open('xb') as file: file.write(body)
            parsed['source']['retrieved_at_utc'] = datetime.now(timezone.utc).isoformat()
            with page_file.open('x', encoding='utf-8') as file: json.dump(parsed, file, ensure_ascii=False, indent=2)
            manifest['pages'][str(number)] = {'signature': expected, 'raw_sha256': hashlib.sha256(body).hexdigest(), 'page_sha256': hashlib.sha256(page_file.read_bytes()).hexdigest()}
            save_atomic(manifest_path, manifest)
        pages.append(parsed)
        result = aggregate(manifest, pages)
        save_atomic(output / 'catalog-index.json', result)
        print(f"Страница {number}/{source['pages']}: планов в индексе {len(result['items'])}.", flush=True)
    return result


def main():
    parser = argparse.ArgumentParser(description='Собрать страницы публичного каталога ДГТУ с сохранением исходников.')
    parser.add_argument('--out', type=Path, required=True)
    parser.add_argument('--max-pages', type=int, default=100)
    parser.add_argument('--delay', type=float, default=1.0)
    parser.add_argument('--resume', action='store_true')
    args = parser.parse_args()
    result = collect(args.out, args.max_pages, args.delay, args.resume)
    print('Индекс полный:', result['source']['complete'], flush=True)


if __name__ == '__main__': main()
