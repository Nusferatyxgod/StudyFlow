"""Audit archival DGTU teaching observations; optionally seed empty_catalog assignments."""
import argparse
from collections import Counter, defaultdict
import gzip
import hashlib
import json
import os
from pathlib import Path
import re
import unicodedata
from urllib.error import HTTPError
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener

ARCHIVE = Path(__file__).resolve().parents[1] / 'database/snapshots/dgtu-2026-11-09.named.jsonl.gz'
ARCHIVE_HASH = '6ac372719849034b7a73b6c35ad95975b523092755cfec8bfd0ebf5b3f6fa9dd'
MIN_DATES = 3
OFFICIAL_ROOM_SOURCE = 'https://donstu.ru/index1.php'
OFFICIAL_ROOM_CHECKED = '2026-12-05'
OFFICIAL_ROOM_PROFILES = {
    '1-424': ('ПК',
              'В перечне ДГТУ для аудитории перечислены стационарные компьютеры.'),
    '25-111': ('ПК',
               'В перечне ДГТУ аудитория обозначена компьютерным классом и указаны компьютеры.'),
}
NAME = re.compile(r"[А-ЯЁа-яё]{2,}(?:[-’'][А-ЯЁа-яё]{2,})?(?: [А-ЯЁа-яё]{2,}(?:[-’'][А-ЯЁа-яё]{2,})?){2}")
INITIALS = re.compile(r"[А-ЯЁа-яё]{2,}(?:[-’'][А-ЯЁа-яё]{2,})? [А-ЯЁа-яё]\. [А-ЯЁа-яё]\.")
ROOM = re.compile(r'[1-9]\d?[-–]\d{1,4}[а-яa-z]?')
SPORT_ROOM = re.compile(r'\+?(?:спортзал|спортивный зал|спортплощадка|спортивная площадка|бассейн)(?: ?[1-9]\d?)?')
LAB = re.compile(r'^(?:лаб(?:ораторная)?|лр)\.?\s+')
PRACTICAL = re.compile(r'^(?:практ(?:ическое)?|практика|пр|сем)\.?\s+')
LECTURE = re.compile(r'^(?:лек(?:ция)?|лк)\.?\s+')
SPORT_SUBJECT = re.compile(r'физическ[а-я]*\s+культур|физическ[а-я]*\s+воспитан|спортивн[а-я]*\s+подготовк')
USE_LABELS = {'lecture': 'Лекции', 'practical': 'Практические занятия',
              'laboratory': 'Лабораторные занятия', 'sport': 'Спортивные занятия'}
COMPUTING = re.compile(r'программирован|алгоритм|баз[аы]\s+данных|структур[аы]\s+данных|вычислительн|компьютерн|информационн[а-я]*\s+(?:систем|технолог)|машинн[а-я]*\s+обучен|сетев[а-я]*\s+технолог')


def normalize(value):
    return ' '.join(unicodedata.normalize('NFKC', value).casefold().replace('ё', 'е').split())


def learning_kind(value):
    if SPORT_SUBJECT.search(value):
        return 'sport'
    for mode, pattern in (('laboratory', LAB), ('practical', PRACTICAL), ('lecture', LECTURE)):
        if pattern.search(value):
            return mode
    return None


def source_id(value):
    return 'archive:' + hashlib.sha256(value.encode('utf-8')).hexdigest()


def digest(path):
    with path.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()


def read_archive(path):
    """Confirm bytes before treating observations as the bundled November archive."""
    actual = digest(path)
    if actual != ARCHIVE_HASH:
        raise ValueError(f'Archive SHA-256 does not match the tracked November snapshot: {actual}')
    with gzip.open(path, 'rt', encoding='utf-8') as stream:
        return analyze(json.loads(next(stream)), map(json.loads, stream), actual)


def analyze(header, rows, archive_hash):
    if header['schema'] != 'studyflow-public-archive-v1' or header['teachersAnonymized']:
        raise ValueError('The named public DGTU archive is required.')
    observed = defaultdict(set)
    subject_aliases, teacher_aliases = defaultdict(set), defaultdict(set)
    room_days = defaultdict(set)
    computing_days, computing_lab_days, computing_subjects = defaultdict(set), defaultdict(set), defaultdict(set)
    room_subject_days, room_use_days = defaultdict(set), defaultdict(lambda: defaultdict(set))
    count = 0
    for row in rows:
        count += 1
        day = row['date']
        subject, teacher, room = (row[k].strip() for k in ('subject', 'teacher', 'room'))
        if subject:
            subject_aliases[normalize(subject)].add(subject)
        if teacher:
            teacher_aliases[normalize(teacher)].add(teacher)
        if subject and teacher:
            observed[subject, teacher].add(day)
        room_norm = normalize(room)
        if ROOM.fullmatch(room_norm) or SPORT_ROOM.fullmatch(room_norm):
            room_days[room].add(day)
            subject_norm = normalize(subject)
            kind = learning_kind(subject_norm)
            if kind:
                room_use_days[room][kind].add(day)
            if kind in ('laboratory', 'practical') and COMPUTING.search(subject_norm):
                computing_days[room].add(day)
                if kind == 'laboratory':
                    computing_lab_days[room].add(day)
                computing_subjects[room].add(subject)
                room_subject_days[room, subject].add(day)
    if count != header['rowCount']:
        raise ValueError('Unexpected archive row count.')
    observations = []
    eligibility = Counter()
    for (subject, teacher), days in sorted(observed.items()):
        status = (
            'needs_identity_review' if INITIALS.fullmatch(teacher) else
            'not_full_name' if not NAME.fullmatch(teacher) else
            'subject_label_ambiguous' if len(subject_aliases[normalize(subject)]) != 1 else
            'teacher_label_ambiguous' if len(teacher_aliases[normalize(teacher)]) != 1 else
            'insufficient_distinct_dates' if len(days) < MIN_DATES else
            'eligible'
        )
        eligibility[status] += 1
        observations.append({'subject': subject, 'teacher': teacher, 'distinctDates': len(days),
                             'firstObserved': min(days), 'lastObserved': max(days), 'eligibility': status})
    room_hints = []
    for room, days in room_days.items():
        if len(days) < MIN_DATES:
            continue
        by_kind = {kind: len(dates) for kind, dates in sorted(room_use_days[room].items())}
        dominant = [kind for kind, n in by_kind.items() if n >= MIN_DATES and n * 3 >= len(days) * 2]
        usage = dominant[0] if len(dominant) == 1 else 'mixed' if sum(n >= MIN_DATES for n in by_kind.values()) > 1 else 'unknown'
        examples = sorted(computing_subjects[room], key=lambda s: (-len(room_subject_days[room, s]), s))[:5]
        room_hints.append({'room': room, 'status': 'needs_verification', 'observedUse': usage,
                           'computingDistinctDates': len(computing_days[room]),
                           'computingLabDistinctDates': len(computing_lab_days[room]),
                           'allDistinctDates': len(days), 'useDistinctDates': by_kind,
                           'examples': [{'subject': s, 'distinctDates': len(room_subject_days[room, s])} for s in examples]})
    room_hints.sort(key=lambda r: (-r['computingDistinctDates'], r['room']))
    room_usage = Counter(r['observedUse'] for r in room_hints)
    return {'snapshot': {'source': header['source'], 'date': header['snapshotDate'], 'sha256': archive_hash, 'rows': count},
            'policy': {'teacherLinks': 'historical_observation_not_verified_qualification', 'minimumDistinctDates': MIN_DATES,
                       'roomHints': 'observed_use_only_no_equipment_room_type_or_capacity_inference'},
            'counts': {'teacherSubjectObservations': len(observations),
                       'eligibleTeacherSubjectObservations': eligibility['eligible'],
                       'eligibleSubjects': len({r['subject'] for r in observations if r['eligibility'] == 'eligible'}),
                       'needsVerificationRooms': len(room_hints), 'roomUses': dict(sorted(room_usage.items())),
                       'archiveItLabRooms': sum(r['computingLabDistinctDates'] >= MIN_DATES for r in room_hints),
                       'eligibility': dict(sorted(eligibility.items()))},
            'teacherSubjectObservations': observations, 'roomHints': room_hints}


def catalog_plan(report, catalog):
    """Only exact, unambiguous archive bindings for subjects with no assigned teacher."""
    def index(rows):
        result = defaultdict(list)
        for row in rows:
            result[normalize(row['name'])].append(row)
        return result

    subjects, teachers, rooms = (index(catalog[k]) for k in ('subjects', 'teachers', 'rooms'))

    def match(index_by_name, label):
        rows = index_by_name[normalize(label)]
        if len(rows) == 1 and rows[0]['name'] == label and source_id(label) in (rows[0].get('sourceIds') or []):
            return rows[0]
        return None

    planned = {}
    skipped = Counter()
    for row in report['teacherSubjectObservations']:
        if row['eligibility'] != 'eligible':
            continue
        subject, teacher = match(subjects, row['subject']), match(teachers, row['teacher'])
        if subject is None or teacher is None:
            skipped['missing_or_ambiguous_exact_archive_binding'] += 1
            continue
        if subject.get('teacherIds') is None or subject['teacherIds']:
            skipped['existing_assignments_preserved'] += 1
            continue
        if teacher['id'] <= 0 or subject['id'] <= 0:
            raise ValueError('Invalid Catalog ID.')
        batch = planned.setdefault(subject['id'], {'subjectId': subject['id'], 'subject': subject['name'],
                                                   'code': subject.get('code'), 'teacherIds': set()})
        batch['teacherIds'].add(teacher['id'])
    changes = [{**x, 'teacherIds': sorted(x['teacherIds'])} for _, x in sorted(planned.items())]
    room_changes = []
    hints = {row['room']: row for row in report['roomHints']}
    for label in sorted(hints.keys() | OFFICIAL_ROOM_PROFILES.keys()):
        room = match(rooms, label)
        if room is None:
            skipped['room_not_exactly_bound_to_archive'] += 1
            continue
        if room.get('characteristics') is not None:
            skipped['room_characteristics_preserved'] += 1
            continue
        if label in OFFICIAL_ROOM_PROFILES:
            profile, statement = OFFICIAL_ROOM_PROFILES[label]
            characteristics = {
                'status': 'confirmed', 'fields': ['profile'], 'profile': profile,
                'reason': 'Подтверждена запись на сайте ДГТУ, не фактическая инвентаризация. Количество ПК и вместимость не указаны.',
                'evidence': [{'field': 'profile', 'value': statement, 'sourceUrl': OFFICIAL_ROOM_SOURCE,
                              'checkedOn': OFFICIAL_ROOM_CHECKED}],
            }
        else:
            hint = hints[label]
            archive_lab = hint['computingLabDistinctDates'] >= MIN_DATES
            catalog_lab = normalize(room.get('roomType') or '') == 'лаборатория'
            archive_pc = archive_lab or (catalog_lab and hint['computingDistinctDates'] >= MIN_DATES)
            usage = hint['observedUse']
            if archive_pc:
                profile = 'ПК'
                trigger = (f"В архиве ИТ-лабораторные отмечены в {hint['computingLabDistinctDates']} разные даты. "
                           "Лабораторное использование наблюдалось; официальный тип аудитории из этого не следует."
                           if archive_lab else
                           f"Справочник указывает тип «Лаборатория»; ИТ-практики или лабораторные в архиве были в "
                           f"{hint['computingDistinctDates']} разные даты.")
            elif usage in USE_LABELS:
                profile = f"{USE_LABELS[usage]} · по архиву"
                trigger = f"{USE_LABELS[usage]} отмечены в {hint['useDistinctDates'][usage]} из {hint['allDistinctDates']} дат."
            elif usage == 'mixed':
                profile = 'Смешанное использование · по архиву'
                trigger = 'Повторяются занятия разных видов; один вид устойчиво не преобладает.'
            else:
                profile = 'Назначение не определено · по архиву'
                trigger = 'В архиве недостаточно подтверждений одного устойчивого вида использования.'
            characteristics = {
                'status': 'observed', 'fields': ['profile'], 'profile': profile,
                'reason': (f"Архив ДГТУ от {report['snapshot']['date']}. {trigger} "
                           "Фактическое оборудование, количество ПК и вместимость эта запись не подтверждает."),
            }
        room_changes.append({'roomId': room['id'], 'room': room['name'], 'characteristics': characteristics})
    return changes, room_changes, dict(sorted(skipped.items()))


class NoRedirects(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


class CatalogApi:
    def __init__(self, base):
        url = urlsplit(base)
        if (url.scheme != 'http' or url.hostname != '127.0.0.1' or not url.port or url.username
                or url.password or url.path or url.query or url.fragment):
            raise ValueError('Provide only a local URL, e.g. http://127.0.0.1:38080')
        self.base = base
        self.opener = build_opener(ProxyHandler({}), NoRedirects())
        self.token = None

    def request(self, method, path, body=None):
        headers = {'Content-Type': 'application/json'}
        if self.token:
            headers['Authorization'] = 'Bearer ' + self.token
        req = Request(self.base + path, None if body is None else json.dumps(body).encode(), headers, method=method)
        with self.opener.open(req, timeout=30) as reply:
            return json.load(reply)


def apply_plan(api, changes, room_changes):
    """Apply additive links only; changed subjects are skipped, never retried blindly."""
    results = {'updatedSubjects': 0, 'addedLinks': 0, 'observedRoomProfiles': 0, 'officialSourceRoomProfiles': 0, 'conflictsSkipped': 0}
    # These requests are deliberately separate: callers must suspend concurrent Catalog writes.
    for change in changes:
        try:
            row = api.request('PUT', f"/api/catalog/subjects/{change['subjectId']}",
                              {'name': change['subject'], 'code': change['code'],
                               'teacherIds': change['teacherIds'], 'expectedTeacherIds': []})
        except HTTPError as e:
            e.close()
            if e.code not in (404, 409):
                raise
            results['conflictsSkipped'] += 1
            continue
        if sorted(row['teacherIds']) != change['teacherIds']:
            raise ValueError('The saved assignments do not match the approved plan.')
        results['addedLinks'] += len(row['teacherIds'])
        results['updatedSubjects'] += 1
    if room_changes:
        fresh_rooms = {row['id']: row for row in api.request('GET', '/api/catalog/snapshot')['rooms']}
        for change in room_changes:
            identifier = change['roomId']
            current = fresh_rooms.get(identifier)
            if (not current or current['name'] != change['room'] or current.get('characteristics') is not None
                    or source_id(change['room']) not in (current.get('sourceIds') or [])):
                results['conflictsSkipped'] += 1
                continue
            try:
                saved = api.request('PUT', f'/api/catalog/rooms/{identifier}/characteristics?onlyIfAbsent=true', change['characteristics'])
            except HTTPError as e:
                e.close()
                if e.code not in (404, 409):
                    raise
                results['conflictsSkipped'] += 1
                continue
            expected = change['characteristics']
            if (saved['status'] != expected['status'] or saved['fields'] != ['profile'] or saved.get('computerCount') is not None
                    or saved.get('requirements') is not None or saved.get('evidence') != expected.get('evidence')):
                raise ValueError('The Catalog returned unexpected room characteristics.')
            results['observedRoomProfiles' if saved['status'] == 'observed' else 'officialSourceRoomProfiles'] += 1
    return results


def verify_review(review, proposed):
    """Allow only the very plan already inspected for this installation and archive."""
    if (review.get('snapshot') != proposed['snapshot'] or review.get('policy') != proposed['policy']
            or review.get('catalog') != proposed['catalog']):
        raise ValueError('The reviewed archive, target or Catalog plan changed; make and review a new preview.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--archive', type=Path, default=ARCHIVE)
    parser.add_argument('--output', type=Path, required=True, help='New local report file; no overwrite')
    parser.add_argument('--url', help='Optional localhost Catalog preview or application')
    apply = parser.add_mutually_exclusive_group()
    apply.add_argument('--apply-isolated', action='store_true', help='Explicitly apply to a separate disposable instance')
    apply.add_argument('--apply-reviewed', type=Path, help='Apply on 18080 only with an unchanged preview explicitly reviewed')
    args = parser.parse_args()
    if args.output.exists():
        parser.error('Report output must be a new file.')
    completion = args.output.with_name(args.output.name + '.applied.json')
    applying = args.apply_isolated or args.apply_reviewed is not None
    if applying and completion.exists():
        parser.error('Completion report output must also be a new file.')
    api = CatalogApi(args.url) if args.url else None
    if args.apply_isolated and (api is None or urlsplit(api.base).port in (18080, 28080)):
        parser.error('Application requires a separate isolated instance; known active and shared QA ports are blocked.')
    if args.apply_reviewed is not None and (api is None or api.base != 'http://127.0.0.1:18080'):
        parser.error('Reviewed application requires the exact target http://127.0.0.1:18080; 28080 is always blocked for writes.')
    review = json.loads(args.apply_reviewed.read_bytes()) if args.apply_reviewed else None
    result = read_archive(args.archive)
    if api is not None:
        api.token = api.request('POST', '/api/auth/login', {'login': 'dispatcher',
                                'password': os.environ['DISPATCHER_PASSWORD']})['token']
        before = api.request('GET', '/api/public/version')
        if applying:
            search = api.request('GET', '/api/public/search?kind=groups')
            if search['total'] != result['snapshot']['rows'] or before['revision'] <= 0:
                raise ValueError('The target instance must contain the full bundled archive.')
        changes, room_changes, skipped = catalog_plan(result, api.request('GET', '/api/catalog/snapshot'))
        result['catalog'] = {'targetUrl': api.base, 'publicVersion': before, 'plannedSubjects': len(changes), 'plannedLinks': sum(len(x['teacherIds']) for x in changes),
                             'plannedObservedRoomProfiles': sum(r['characteristics']['status']=='observed' for r in room_changes),
                             'plannedOfficialSourceRoomProfiles': sum(r['characteristics']['status']=='confirmed' for r in room_changes),
                             'plannedArchivePcProfiles': sum(r['characteristics']['profile']=='ПК' and r['characteristics']['status']=='observed' for r in room_changes),
                             'skipped': skipped,
                             'changes': changes, 'roomProfiles': room_changes}
        if review is not None:
            verify_review(review, result)
        # Recheck the public version immediately before making any Catalog changes.
        if applying and api.request('GET', '/api/public/version') != before:
            raise ValueError('Public timetable changed during preview; make a new preview.')
        # Persist the full audit (including planned IDs) before any request can modify Catalog.
        if applying:
            result['catalog']['applyStatus'] = 'started'
            with args.output.open('x', encoding='utf-8') as report:
                json.dump(result, report, ensure_ascii=False, indent=2)
            result['catalog']['application'] = apply_plan(api, changes, room_changes)
            if api.request('GET', '/api/public/version') != before:
                raise ValueError('Public timetable changed during Catalog application.')
            result['catalog']['applyStatus'] = 'complete'
            with completion.open('x', encoding='utf-8') as report:
                json.dump(result['catalog']['application'], report, ensure_ascii=False, indent=2)
            print(json.dumps(result['catalog']['application'], ensure_ascii=False))
            return
    with args.output.open('x', encoding='utf-8') as report:
        json.dump(result, report, ensure_ascii=False, indent=2)
    summary = result['counts']
    if api is not None:
        summary = {**summary, **{k: result['catalog'][k] for k in
                                 ('plannedSubjects', 'plannedLinks', 'plannedObservedRoomProfiles', 'plannedOfficialSourceRoomProfiles', 'plannedArchivePcProfiles', 'skipped')}}
    print(json.dumps(summary, ensure_ascii=False))


if __name__ == '__main__':
    main()
