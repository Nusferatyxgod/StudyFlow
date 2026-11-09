"""Сохранение публичных ответов ЭИОС ДГТУ. Данные не публикуются в StudyFlow.

Создаёт новый каталог; ранее сохранённые снимки и файлы не перезаписываются.
"""
import argparse
import concurrent.futures
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from zoneinfo import ZoneInfo

try:
    import requests  # Повторное использование HTTPS-соединения; необязательная зависимость.
except ImportError:
    requests = None

BASE = 'https://edu.donstu.ru'
HEADERS = {'User-Agent': 'StudyFlow-schedule-snapshot/1.0 (public timetable research)', 'Accept': 'application/json,text/html;q=0.9,*/*;q=0.8'}
local = threading.local()

def now():
    return dt.datetime.now(ZoneInfo('Europe/Moscow')).isoformat(timespec='seconds')

def digest(data):
    return hashlib.sha256(data).hexdigest()

def write_meta(path, value):
    temporary = path.parent / f'.pending-{uuid.uuid4().hex}.json'
    with temporary.open('x', encoding='utf-8') as output:
        json.dump(value, output, ensure_ascii=False)
    os.replace(temporary, path)

def get(url, root, prefix):
    attempts = []
    run_id = uuid.uuid4().hex[:12]
    for number in range(1, 5):
        # У каждого работника не более одного запроса в секунду.
        previous = getattr(local, 'last', 0)
        time.sleep(max(0, 1.0 - (time.monotonic() - previous)))
        captured = now()
        local.last = time.monotonic()
        status = None
        try:
            if requests is not None:
                if not hasattr(local, 'session'):
                    local.session = requests.Session()
                    local.session.headers.update(HEADERS)
                response = local.session.get(url, timeout=45)
                status, body = response.status_code, response.content
                error = None if status == 200 else f'HTTP {status}'
            else:
                req = urllib.request.Request(url, headers=HEADERS)
                with urllib.request.urlopen(req, timeout=45) as response:
                    status, body = response.status, response.read()
                error = None
        except urllib.error.HTTPError as exc:
            status, body, error = exc.code, exc.read(), str(exc)
        except (urllib.error.URLError, TimeoutError, OSError) as exc:
            body, error = b'', f'{type(exc).__name__}: {exc}'
        except Exception as exc:
            if requests is None or not isinstance(exc, requests.RequestException):
                raise
            body, error = b'', f'{type(exc).__name__}: {exc}'
        attempt_path = f'{prefix}.{run_id}.attempt-{number}.bin'
        if body:
            (root / attempt_path).write_bytes(body)
        attempts.append({'number': number, 'capturedAt': captured, 'status': status, 'error': error, 'file': attempt_path if body else None, 'sha256': digest(body) if body else None})
        parsed = None
        if status == 200:
            try:
                parsed = json.loads(body)
            except (json.JSONDecodeError, UnicodeDecodeError):
                error = 'Ответ не является JSON'
        if status == 200 and isinstance(parsed, dict):
            final = f'{prefix}.{run_id}.json'
            os.replace(root / attempt_path, root / final)
            attempts[-1]['file'] = final
            return {'url': url, 'capturedAt': captured, 'status': status, 'file': final, 'sha256': digest(body), 'attempts': attempts}, parsed
        attempts[-1]['error'] = error or 'Некорректный формат JSON'
        if number < 4:
            time.sleep(min(4 * (2 ** (number - 1)), 30))
    return {'url': url, 'capturedAt': captured, 'status': status, 'file': None, 'sha256': None, 'attempts': attempts}, None

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--out', required=True, type=Path)
    parser.add_argument('--year', default='2026-2027')
    parser.add_argument('--workers', type=int, default=3, choices=range(1, 5))
    parser.add_argument('--resume', action='store_true', help='Продолжить собственный незавершённый снимок, сохранив прежние ответы')
    args = parser.parse_args()
    root = args.out.resolve()
    if args.resume:
        state = json.loads((root / 'collection-state.json').read_text(encoding='utf-8'))
        if state.get('schema') != 'studyflow-dgtu-collection-state-1' or state.get('year') != args.year:
            raise ValueError('Каталог не является совместимым незавершённым снимком указанного года.')
        final_manifest = root / 'manifest.json'
        if final_manifest.exists():
            previous = json.loads(final_manifest.read_text(encoding='utf-8'))
            if previous.get('completeForListedGroups'):
                raise ValueError('Снимок уже завершён; новый запуск не должен его перезаписывать.')
            os.replace(final_manifest, root / f'manifest.partial-{uuid.uuid4().hex}.json')
        started = state['startedAt']
    else:
        root.mkdir(parents=False, exist_ok=False)
        (root / 'raw' / 'schedules').mkdir(parents=True)
        (root / 'metadata').mkdir()
        started = now()
        (root / 'collection-state.json').write_text(json.dumps({'schema': 'studyflow-dgtu-collection-state-1', 'year': args.year, 'startedAt': started}, ensure_ascii=False), encoding='utf-8')
    sources = []
    values = {}
    for key, endpoint in [('groups', 'raspGrouplist'), ('teachers', 'raspTeacherlist'), ('rooms', 'raspAudlist')]:
        url = BASE + '/api/' + endpoint + '?' + urllib.parse.urlencode({'year': args.year})
        meta_path = root / 'metadata' / f'base-{key}.json'
        if meta_path.exists():
            meta = json.loads(meta_path.read_text(encoding='utf-8'))
            body = (root / meta['file']).read_bytes()
            if digest(body) != meta['sha256']:
                raise ValueError(f'Изменился сохранённый справочник {key}; восстановление остановлено.')
            parsed = json.loads(body)
        else:
            meta, parsed = get(url, root, f'raw/{endpoint}')
            if parsed is not None and isinstance(parsed.get('data'), list):
                write_meta(meta_path, meta)
        sources.append({'kind': key, **meta})
        if parsed is None or not isinstance(parsed.get('data'), list):
            raise RuntimeError(f'Не удалось получить справочник {key}; частичные данные сохранены в {root}')
        values[key] = parsed['data']
    rows = values['groups']
    ids = [row.get('id') for row in rows]
    if any(not isinstance(x, int) for x in ids) or len(set(ids)) != len(ids):
        raise RuntimeError(f'Неверные или повторяющиеся ID групп; исходные файлы сохранены в {root}')
    print(f'Групп в источнике: {len(ids)}. Начат сбор ответов.', flush=True)
    statuses = []
    def fetch(group):
        group_id = group['id']
        url = BASE + '/api/Rasp?' + urllib.parse.urlencode({'idGroup': group_id, 'year': args.year})
        meta, parsed = get(url, root, f'raw/schedules/group-{group_id}')
        rasp = (parsed.get('data') or {}).get('rasp') if isinstance(parsed, dict) and isinstance(parsed.get('data'), dict) else None
        state = 'failed' if not isinstance(rasp, list) else ('success' if rasp else 'empty')
        if state == 'failed' and parsed is not None:
            meta['error'] = 'В ответе отсутствует массив data.rasp'
        result = {'groupId': group_id, 'groupName': group.get('name'), 'facultyId': group.get('facultyID'), 'faculty': group.get('facul'), 'state': state, 'lessonRows': len(rasp) if isinstance(rasp, list) else None, **meta}
        path = root / 'metadata' / f'group-{group_id}.{uuid.uuid4().hex}.json'
        write_meta(path, result)
        return result
    # Успешно сохранённые ранее ответы перепроверяются по контрольной сумме.
    saved = {}
    for path in (root / 'metadata').glob('group-*.json'):
        try:
            item = json.loads(path.read_text(encoding='utf-8'))
        except (json.JSONDecodeError, UnicodeDecodeError):
            # Прерванная запись сохраняется на диске, а группу можно запросить повторно.
            print(f'Пропущен повреждённый промежуточный отчёт: {path.name}', flush=True)
            continue
        if item['groupId'] not in ids:
            raise ValueError(f'Неизвестная группа в {path.name}')
        if item['state'] in ('success', 'empty'):
            body = (root / item['file']).read_bytes()
            if digest(body) != item['sha256']:
                raise ValueError(f'Контрольная сумма не совпадает: {item["file"]}')
            saved[item['groupId']] = item
    statuses.extend(saved.values())
    remaining = [row for row in rows if row['id'] not in saved]
    print(f'Ранее проверено ответов: {len(saved)}; осталось: {len(remaining)}.', flush=True)
    with concurrent.futures.ThreadPoolExecutor(max_workers=args.workers) as pool:
        futures = [pool.submit(fetch, row) for row in remaining]
        for future in concurrent.futures.as_completed(futures):
            result = future.result()
            statuses.append(result)
            if len(statuses) % 50 == 0 or len(statuses) == len(rows):
                print(f"Групп обработано: {len(statuses)}/{len(rows)}; ошибок: {sum(x['state'] == 'failed' for x in statuses)}", flush=True)
    statuses.sort(key=lambda item: item['groupId'])
    counts = {key: sum(x['state'] == key for x in statuses) for key in ('success', 'empty', 'failed')}
    counts['rows'] = sum(x['lessonRows'] or 0 for x in statuses)
    result = {'schema': 'studyflow-dgtu-raw-snapshot-1', 'organization': 'Донской государственный технический университет', 'source': BASE, 'academicYear': args.year, 'startedAt': started, 'finishedAt': now(), 'groupCount': len(rows), 'counts': counts, 'completeForListedGroups': counts['failed'] == 0, 'notes': ['Публичный снимок источника на время сбора, не гарантия отсутствия ошибок или покрытия всех подразделений.', 'Записи разных групп не объединены; исходные поля и ответы сохранены.', 'Пустой ответ не доказывает отсутствие будущих занятий.', 'Не содержит нормативную нагрузку, достоверную вместимость, оснащение или ограничения доступности.', 'Это сырой снимок, не формат импорта StudyFlow JSON 0.1.'], 'baseSources': sources, 'groups': statuses}
    write_meta(root / 'manifest.json', result)
    print(json.dumps({'path': str(root), 'groupCount': len(rows), 'counts': counts, 'completeForListedGroups': counts['failed'] == 0}, ensure_ascii=False), flush=True)

if __name__ == '__main__':
    main()
