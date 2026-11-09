"""Офлайн-конвертация сырого снимка ДГТУ в небольшие наборы StudyFlow JSON 0.1.

Сетевой запрос делается только для официальной страницы названий факультетов;
все групповые расписания читаются из снимка с проверкой SHA-256.
"""
from collections import defaultdict
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import urllib.parse
import urllib.request
from datetime import datetime
from zoneinfo import ZoneInfo

import dgtu_parser as parser
import dgtu_verify_dataset as verifier


def main():
    args = argparse.ArgumentParser()
    args.add_argument('--snapshot', required=True, type=Path)
    args.add_argument('--out', required=True, type=Path)
    args.add_argument('--batch-size', type=int, default=50, choices=range(1, 101))
    args.add_argument('--allow-incomplete', action='store_true', help='Явно исключить группы с ошибками запроса и отметить их в отчёте')
    args.add_argument('--dotnet', type=Path, help='Путь к dotnet для проверки реальным импортёром')
    args.add_argument('--validator', type=Path, help='Собранный Planning.Tests.dll с --validate-json-folder')
    args = args.parse_args()
    if bool(args.dotnet) != bool(args.validator):
        raise ValueError('Укажите --dotnet и --validator вместе.')
    raw = args.snapshot.resolve()
    output = args.out.resolve()
    manifest = json.loads((raw / 'manifest.json').read_text(encoding='utf-8'))
    if manifest['schema'] != 'studyflow-dgtu-raw-snapshot-1' or manifest['academicYear'] != parser.ACADEMIC_YEAR:
        raise ValueError('Неподдерживаемый тип снимка или учебный год.')
    if not manifest['completeForListedGroups'] and not args.allow_incomplete:
        raise ValueError('Снимок содержит неудачные запросы. Сначала разберите ошибки и повторите сбор.')
    output.mkdir(parents=False, exist_ok=False)
    html_url = 'https://edu.donstu.ru/Dek/Default.aspx'
    request = urllib.request.Request(html_url, headers={'User-Agent': parser.USER_AGENT})
    captured = datetime.now(ZoneInfo('Europe/Moscow')).isoformat(timespec='seconds')
    with urllib.request.urlopen(request, timeout=60) as response:
        html_status, html = response.status, response.read()
    (output / 'faculties-source.html').write_bytes(html)
    (output / 'faculties-source.json').write_text(json.dumps({'url': html_url, 'capturedAt': captured, 'status': html_status, 'sha256': hashlib.sha256(html).hexdigest()}, ensure_ascii=False, indent=2), encoding='utf-8')
    base_sources = {item['kind']: item for item in manifest['baseSources']}
    schedule_sources = {item['groupId']: item for item in manifest['groups']}

    def from_meta(meta):
        file = meta.get('file')
        path = (raw / file).resolve() if file else None
        if path is not None and not path.is_relative_to(raw):
            raise ValueError(f'Путь источника находится за пределами снимка: {file}')
        body = path.read_bytes() if path is not None else None
        if body is not None and hashlib.sha256(body).hexdigest() != meta['sha256']:
            raise ValueError(f'Не совпадает SHA-256: {file}')
        parsed = json.loads(body) if body is not None else None
        return parser.FetchResult(meta['url'], meta['status'], meta['capturedAt'], body, parsed, meta.get('error'))

    def offline_fetch(url, **_kwargs):
        parsed_url = urllib.parse.urlparse(url)
        endpoint = parsed_url.path.rsplit('/', 1)[-1].lower()
        if parsed_url.path.lower() == '/dek/default.aspx':
            return parser.FetchResult(html_url, html_status, captured, html, None, None)
        if endpoint == 'raspgrouplist':
            return from_meta(base_sources['groups'])
        if endpoint == 'raspteacherlist':
            return from_meta(base_sources['teachers'])
        if endpoint == 'raspaudlist':
            return from_meta(base_sources['rooms'])
        if endpoint == 'rasp':
            group_id = int(urllib.parse.parse_qs(parsed_url.query)['idGroup'][0])
            return from_meta(schedule_sources[group_id])
        raise ValueError(f'Неизвестный офлайн-источник: {url}')

    parser.fetch = offline_fetch
    rows = from_meta(base_sources['groups']).json_data['data']
    if len(schedule_sources) != len(manifest['groups']) or {int(row['id']) for row in rows} != set(schedule_sources):
        raise ValueError('Список групп снимка не совпадает с исходным справочником.')
    buckets = defaultdict(list)
    names = {}
    for row in rows:
        status = schedule_sources.get(int(row['id']))
        if status is None:
            raise ValueError(f'Нет статуса группы {row["id"]} в исходном снимке.')
        if status['state'] == 'failed':
            continue
        fid = row.get('facultyID')
        fid = int(fid) if fid is not None else None
        buckets[fid].append(int(row['id']))
        label = row.get('facul')
        if label:
            if fid in names and names[fid] != label:
                raise ValueError(f'У факультета {fid} несколько названий в источнике: {names[fid]}, {label}')
            names[fid] = label
    outputs = []
    stamp = datetime.now(ZoneInfo('Europe/Moscow')).strftime('%Y%m%dT%H%M%S%z')
    for fid, group_ids in sorted(buckets.items(), key=lambda pair: (-1 if pair[0] is None else pair[0])):
        faculty_label = names.get(fid, '')
        for offset in range(0, len(group_ids), args.batch_size):
            selected = group_ids[offset:offset + args.batch_size]
            part = offset // args.batch_size + 1
            name = f'faculty-{fid if fid is not None else "unknown"}-part-{part:03}'
            parser.TARGET_FACULTIES = {fid: faculty_label}
            collector = parser.Collector(output / name, workers=2, limit_groups=None)
            collector.group_ids = set(selected)
            collector.started_at = manifest['startedAt']
            # Страница факультетов получена позже групповых ответов и тоже является источником.
            collector.capture_finished_at = max(manifest['finishedAt'], captured)
            collector.dataset_id = f'dgtu-{manifest["academicYear"]}-{stamp}-{fid if fid is not None else "unknown"}-{part:03}'
            zip_path = collector.run()
            check = verifier.verify(collector.out_dir)
            actual_files = [p for p in collector.out_dir.rglob('*') if p.is_file()]
            size = sum(p.stat().st_size for p in actual_files)
            expected_rows = sum(schedule_sources[gid]['lessonRows'] or 0 for gid in selected)
            if check['counts']['groups'] != len(selected) or check['rawRows'] != expected_rows:
                raise ValueError(f'Не совпадают группы или число строк в {name}')
            import_validation = None
            if args.dotnet:
                completed = subprocess.run([str(args.dotnet.resolve()), str(args.validator.resolve()), '--validate-json-folder', str(collector.out_dir)], capture_output=True, text=True, encoding='utf-8')
                if completed.returncode:
                    raise ValueError(f'Импортёр отклонил {name}: {completed.stderr or completed.stdout}')
                import_validation = json.loads(completed.stdout.strip().splitlines()[-1])
                if import_validation['groups'] != len(selected) or import_validation['lessons'] != expected_rows:
                    raise ValueError(f'Импортёр вернул другое количество групп или занятий в {name}')
            outputs.append({'directory': name, 'archive': zip_path.name, 'facultyId': fid, 'facultyLabel': faculty_label or None, 'groups': len(selected), 'lessonRows': check['rawRows'], 'completeForRequestedScope': check['completeForRequestedScope'], 'files': len(actual_files), 'uncompressedBytes': size, 'withinImportLimits': len(actual_files) <= 2000 and size <= 128 * 1024 * 1024 and check['rawRows'] <= 100000, 'importerValidation': import_validation, 'verification': check})
            print(f'Проверена часть {name}: групп {len(selected)}, строк {check["rawRows"]}, импортный размер {size} байт', flush=True)
    omitted = [item['groupId'] for item in manifest['groups'] if item['state'] == 'failed']
    summary = {'schema': 'studyflow-dgtu-parts-1', 'sourceSnapshot': str(raw), 'sourceStartedAt': manifest['startedAt'], 'sourceFinishedAt': manifest['finishedAt'], 'sourceComplete': manifest['completeForListedGroups'], 'omittedFailedGroupIds': omitted, 'parts': outputs, 'totalGroups': sum(item['groups'] for item in outputs), 'totalRows': sum(item['lessonRows'] for item in outputs), 'allPartsVerified': bool(outputs) and all(item['withinImportLimits'] for item in outputs), 'allPartsCheckedByStudyFlowImporter': bool(outputs) and bool(args.dotnet) and all(item['importerValidation'] is not None for item in outputs), 'notes': ['Каждая папка — отдельный снимок JSON 0.1, а не единая транзакция всего вуза.', 'Пустые ответы, исходные поля и отсутствие факультета сохранены; отсутствие строк не доказывает отсутствие будущих занятий.', 'Предварительный просмотр и сопоставление в StudyFlow обязательны; никакая часть не публикуется автоматически.']}
    if summary['totalGroups'] != manifest['groupCount'] - len(omitted) or summary['totalRows'] != manifest['counts']['rows']:
        raise ValueError('Итоговое число групп или строк не совпадает с исходным снимком.')
    (output / 'parts-report.json').write_text(json.dumps(summary, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(json.dumps({key: summary[key] for key in ('totalGroups', 'totalRows', 'allPartsVerified')}, ensure_ascii=False), flush=True)


if __name__ == '__main__':
    main()
