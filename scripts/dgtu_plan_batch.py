"""Ограниченный возобновляемый сбор найденных публичных планов ДГТУ.

Это наблюдения страниц, не импорт в StudyFlow и не назначение профиля группам.
"""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import math
import os
from pathlib import Path
import tempfile
import time
import urllib.error

from dgtu_study_plan import fetch_plan, parse_plan, validate_url


def digest(data): return hashlib.sha256(data).hexdigest()


def save_atomic(path, value):
    temp = None
    try:
        with tempfile.NamedTemporaryFile('w', encoding='utf-8', dir=path.parent, prefix=path.name + '.', suffix='.tmp', delete=False) as file:
            temp = Path(file.name)
            json.dump(value, file, ensure_ascii=False, indent=2)
            file.flush()
            os.fsync(file.fileno())
        os.replace(temp, path)
    finally:
        if temp is not None and temp.exists(): temp.unlink()


def read_catalog(path):
    data = path.read_bytes(); catalog = json.loads(data)
    if catalog.get('schema') not in ('studyflow-dgtu-plan-catalog-page-0.1', 'studyflow-dgtu-plan-catalog-index-0.1'):
        raise ValueError('Неподдерживаемый формат страницы каталога.')
    items = catalog.get('items')
    if not isinstance(items, list) or not items: raise ValueError('В каталоге нет планов.')
    seen = set()
    for item in items:
        plan_id = validate_url(item['url'])
        if item['plan_id'] != plan_id or plan_id in seen: raise ValueError('Идентификаторы каталога неоднозначны.')
        seen.add(plan_id)
    return data, catalog


def build_group_index(manifest):
    groups = {}
    for plan_id, record in manifest['plans'].items():
        if record.get('status') not in ('ok', 'review'): continue
        for group in record.get('groups', []):
            if not group.get('source_group_id'): continue
            key = group['source_group_id']
            groups.setdefault(key, []).append({'plan_id': plan_id, 'name': group['name'], 'academic_year': group['academic_year'],
                                               'plan_status': record['status']})
    return {'schema': 'studyflow-dgtu-plan-group-index-0.1', 'catalog': manifest['catalog'], 'groups': groups,
            'notice': 'Это кандидаты по указанным на страницах группам, не подтверждённое назначение профиля. Каталог может быть неполным.'}


def collect(catalog_file, output, limit, delay, resume=False, seed=None):
    if limit < 1 or limit > 200 or not math.isfinite(delay) or delay < 1:
        raise ValueError('За один запуск допустимо 1–200 планов и задержка не менее 1 секунды.')
    if resume and seed is not None:
        raise ValueError('Начальный набор можно указать только при создании нового сбора.')
    catalog_bytes, catalog = read_catalog(catalog_file)
    catalog_hash = digest(catalog_bytes)
    output = Path(output)
    manifest_path = output / 'manifest.json'
    if resume:
        if not manifest_path.is_file(): raise ValueError('Для продолжения нужен manifest.json существующего набора.')
        manifest = json.loads(manifest_path.read_text(encoding='utf-8'))
        if manifest.get('schema') != 'studyflow-dgtu-plan-batch-0.1' or manifest.get('catalog_sha256') != catalog_hash:
            raise ValueError('Каталог или формат набора изменился; исходные файлы не перезаписаны.')
    else:
        output.mkdir(parents=True, exist_ok=False)
        (output / 'raw').mkdir(); (output / 'plans').mkdir()
        manifest = {'schema': 'studyflow-dgtu-plan-batch-0.1', 'created_at_utc': datetime.now(timezone.utc).isoformat(),
                    'catalog_sha256': catalog_hash, 'catalog': catalog['source'], 'plans': {},
                    'notice': 'Обработана ограниченная выборка каталога; отсутствие результата не означает отсутствие плана.'}
        save_atomic(manifest_path, manifest)
        if seed is not None:
            seed = Path(seed)
            seed_manifest_path = seed / 'manifest.json'
            seed_bytes = seed_manifest_path.read_bytes()
            seed_manifest = json.loads(seed_bytes)
            if seed_manifest.get('schema') != 'studyflow-dgtu-plan-batch-0.1' or seed_manifest.get('catalog', {}).get('academic_year') != catalog.get('source', {}).get('academic_year'):
                raise ValueError('Начальный набор относится к другому учебному году или имеет неизвестный формат.')
            expected = {item['plan_id']: item['url'] for item in catalog['items']}
            manifest['seed_manifest_sha256'] = digest(seed_bytes)
            for plan_id, record in seed_manifest.get('plans', {}).items():
                if record.get('status') not in ('ok', 'review') or expected.get(plan_id) != record.get('url'):
                    continue
                raw_data = (seed / 'raw' / f'{plan_id}.html').read_bytes()
                parsed_data = (seed / 'plans' / f'{plan_id}.json').read_bytes()
                if digest(raw_data) != record.get('raw_sha256') or digest(parsed_data) != record.get('parsed_sha256'):
                    raise ValueError(f'Начальный план {plan_id} не прошёл проверку SHA-256.')
                original = json.loads(parsed_data)
                if original.get('source', {}).get('url') != expected[plan_id] or original['source'].get('sha256') != record['raw_sha256']:
                    raise ValueError(f'Источник начального плана {plan_id} не совпадает с каталогом.')
                with (output / 'raw' / f'{plan_id}.html').open('xb') as file: file.write(raw_data)
                with (output / 'plans' / f'{plan_id}.json').open('xb') as file: file.write(parsed_data)
                manifest['plans'][plan_id] = dict(record)
                save_atomic(manifest_path, manifest)
            save_atomic(output / 'group-index.json', build_group_index(manifest))
    attempted = 0
    last_request = None
    for item in catalog['items']:
        plan_id, url = item['plan_id'], item['url']
        record = manifest['plans'].get(plan_id)
        raw = output / 'raw' / f'{plan_id}.html'
        parsed = output / 'plans' / f'{plan_id}.json'
        if record and record.get('status') in ('ok', 'review'):
            if not raw.is_file() or digest(raw.read_bytes()) != record.get('raw_sha256') or not parsed.is_file() or digest(parsed.read_bytes()) != record.get('parsed_sha256'):
                raise ValueError(f'Сохранённый план {plan_id} не прошёл проверку SHA-256; файлы не изменены.')
            continue
        if attempted >= limit: break
        attempted += 1
        try:
            if raw.exists():
                if not record or not record.get('raw_sha256') or digest(raw.read_bytes()) != record['raw_sha256']:
                    raise ValueError(f'Исходный файл плана {plan_id} не соответствует журналу; перезапись запрещена.')
                data = raw.read_bytes()
            else:
                if record and record.get('raw_sha256'):
                    raise ValueError(f'Исходный файл плана {plan_id} отсутствует; перезапись запрещена.')
                if last_request is not None: time.sleep(max(0, delay - (time.monotonic() - last_request)))
                last_request = time.monotonic()
                data = fetch_plan(url)
                with raw.open('xb') as file: file.write(data)
                record = {'url': url, 'raw_sha256': digest(data), 'retrieved_at_utc': datetime.now(timezone.utc).isoformat()}
                manifest['plans'][plan_id] = record
                save_atomic(manifest_path, manifest)
            result = parse_plan(data, url)
            result['source']['retrieved_at_utc'] = record['retrieved_at_utc']
            if parsed.exists(): raise ValueError(f'Отчёт плана {plan_id} уже существует; перезапись запрещена.')
            with parsed.open('x', encoding='utf-8') as file: json.dump(result, file, ensure_ascii=False, indent=2)
            record.update({'status': 'review' if result['issues'] else 'ok', 'rows': len(result['rows']),
                           'parsed_sha256': digest(parsed.read_bytes()), 'issues': result['issues'],
                           'groups': [{'name': g['name'], 'source_group_id': g['source_group_id'], 'academic_year': g['academic_year']} for g in result['groups']]})
            record.pop('error', None)
            print(f"План {plan_id}: строк {len(result['rows'])}, групп {len(result['groups'])}, замечаний {len(result['issues'])}.", flush=True)
        except (ValueError, OSError, urllib.error.URLError, json.JSONDecodeError) as error:
            if isinstance(error, ValueError) and ('перезапись запрещена' in str(error) or 'не соответствует журналу' in str(error)):
                raise
            record = record or {'url': url}
            record.update({'status': 'error', 'error': str(error)[:500]})
            manifest['plans'][plan_id] = record
            print(f'План {plan_id}: ошибка, источник сохранён при наличии.', flush=True)
        save_atomic(manifest_path, manifest)
        save_atomic(output / 'group-index.json', build_group_index(manifest))
    save_atomic(output / 'group-index.json', build_group_index(manifest))
    return manifest


def main():
    parser = argparse.ArgumentParser(description='Считать ограниченный список планов из ранее сохранённой страницы каталога.')
    parser.add_argument('--catalog', type=Path, required=True)
    parser.add_argument('--out', type=Path, required=True)
    parser.add_argument('--limit', type=int, default=30)
    parser.add_argument('--delay', type=float, default=1.0)
    parser.add_argument('--resume', action='store_true')
    parser.add_argument('--seed', type=Path, help='Ранее проверенный набор того же учебного года')
    args = parser.parse_args()
    result = collect(args.catalog, args.out, args.limit, args.delay, args.resume, args.seed)
    counts = {status: sum(1 for x in result['plans'].values() if x.get('status') == status) for status in ('ok', 'review', 'error')}
    print('Результаты:', json.dumps(counts, ensure_ascii=False), flush=True)


if __name__ == '__main__': main()
