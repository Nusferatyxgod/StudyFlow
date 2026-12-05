"""Bulk seed the reviewed local DGTU catalog from exact archive IDs (not name merges)."""
import argparse
from collections import defaultdict
import gzip
import json
from pathlib import Path
import re
import subprocess

from dgtu_archive_enrichment import ARCHIVE, ARCHIVE_HASH, INITIALS, NAME, digest, source_id

NAMESPACE = 'dgtu-preview-2026-11-09'
PREVIEW = 'studyflow-preview-dac11cf'
INITIAL_LABEL = re.compile(r"[А-ЯЁа-яё]{2,}(?:[-’'][А-ЯЁа-яё]{2,})? [А-ЯЁа-яё]\.\s*[А-ЯЁа-яё]\.")
NON_PERSON = {'не указан', 'не назначен', 'по расписанию'}

def pairs_from_archive(path):
    if digest(path) != ARCHIVE_HASH:
        raise ValueError('Unexpected DGTU snapshot hash')
    pairs = defaultdict(set)
    with gzip.open(path, 'rt', encoding='utf-8') as inp:
        header = json.loads(next(inp))
        assert not header['teachersAnonymized'] and header['schema'] == 'studyflow-public-archive-v1'
        rows = 0
        for line in inp:
            rows += 1
            r = json.loads(line)
            subject, teacher = r['subject'].strip(), r['teacher'].strip()
            if not subject or r.get('replacementStatus') == 'cancelled':
                continue
            if teacher.casefold() in NON_PERSON or not (NAME.fullmatch(teacher) or INITIALS.fullmatch(teacher) or INITIAL_LABEL.fullmatch(teacher)):
                continue
            pairs[subject, teacher].add(r['date'])
        if rows != header['rowCount']:
            raise ValueError('Unexpected DGTU snapshot row count')
    return [(source_id(subject), source_id(teacher), len(days)) for (subject, teacher), days in sorted(pairs.items())]

def prepare_sql(pairs, commit):
    payload = ''.join('\t'.join(map(str, row)) + '\n' for row in pairs)
    return r"""BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '90s';
DO $$ BEGIN
 IF (SELECT count(*) FROM catalog_source_bindings WHERE namespace='dgtu-preview-2026-11-09' AND kind='groups') <> 3082
 OR (SELECT count(*) FROM catalog_source_bindings WHERE namespace='dgtu-preview-2026-11-09' AND kind='subjects') <> 7589
 OR (SELECT count(*) FROM catalog_source_bindings WHERE namespace='dgtu-preview-2026-11-09' AND kind='teachers') <> 2225
 THEN RAISE EXCEPTION 'This is not the expected complete DGTU catalog'; END IF;
END $$;
LOCK TABLE teacher_subjects, subjects, teachers, student_groups, catalog_source_bindings IN SHARE ROW EXCLUSIVE MODE;
CREATE TEMP TABLE candidates(subject_source text, teacher_source text, date_count int) ON COMMIT DROP;
COPY candidates FROM STDIN;
""" + payload + '\\.\n' + r"""
CREATE TEMP TABLE exact_pairs ON COMMIT DROP AS
SELECT DISTINCT t.id teacher_id, s.id subject_id, c.date_count
FROM candidates c
JOIN catalog_source_bindings sb ON sb.namespace='dgtu-preview-2026-11-09' AND sb.kind='subjects' AND sb.external_id=c.subject_source
JOIN catalog_source_bindings tb ON tb.namespace=sb.namespace AND tb.kind='teachers' AND tb.external_id=c.teacher_source
JOIN subjects s ON s.id=sb.catalog_id
JOIN teachers t ON t.id=tb.catalog_id
WHERE convert_to(s.name,'UTF8') = convert_to(coalesce(sb.original->>'name',s.name),'UTF8')
AND convert_to(t.name,'UTF8') = convert_to(coalesce(tb.original->>'name',t.name),'UTF8');
CREATE TEMP TABLE approved_before ON COMMIT DROP AS SELECT * FROM teacher_subjects;
CREATE TEMP TABLE add_links ON COMMIT DROP AS
SELECT DISTINCT p.teacher_id,p.subject_id FROM exact_pairs p
WHERE NOT EXISTS(SELECT 1 FROM approved_before m WHERE m.subject_id=p.subject_id);
CREATE TEMP TABLE fill_groups ON COMMIT DROP AS
SELECT g.id FROM student_groups g WHERE g.student_count IS NULL AND EXISTS (
 SELECT 1 FROM catalog_source_bindings b WHERE b.namespace='dgtu-preview-2026-11-09' AND b.kind='groups' AND b.catalog_id=g.id);
SELECT json_build_object('archiveLinks',(SELECT count(*) FROM exact_pairs),
 'linksToAdd',(SELECT count(*) FROM add_links),'subjectsToFill',(SELECT count(distinct subject_id) FROM add_links),
 'teachersInNewLinks',(SELECT count(distinct teacher_id) FROM add_links),'preservedLinks',(SELECT count(*) FROM approved_before),
 'groupsToFill',(SELECT count(*) FROM fill_groups),'groupsAlreadySet',(SELECT count(*) FROM student_groups WHERE student_count IS NOT NULL),
 'mode', '""" + ('apply' if commit else 'preview') + r"""');
INSERT INTO teacher_subjects(teacher_id,subject_id) SELECT teacher_id,subject_id FROM add_links;
UPDATE student_groups g SET student_count=30 FROM fill_groups f WHERE g.id=f.id AND g.student_count IS NULL;
DO $$ BEGIN
 IF EXISTS(SELECT * FROM approved_before EXCEPT SELECT * FROM teacher_subjects)
 OR EXISTS(SELECT * FROM add_links EXCEPT SELECT * FROM teacher_subjects)
 OR EXISTS(SELECT 1 FROM student_groups g JOIN fill_groups f ON g.id=f.id WHERE g.student_count IS DISTINCT FROM 30)
 THEN RAISE EXCEPTION 'Catalog verification failed'; END IF;
END $$;
""" + ('COMMIT;\n' if commit else 'ROLLBACK;\n')

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--apply', action='store_true')
    parser.add_argument('--backup-manifest', type=Path)
    args = parser.parse_args()
    if args.apply:
        if not args.backup_manifest:
            parser.error('--apply requires --backup-manifest')
        manifest = json.loads(args.backup_manifest.read_text(encoding='utf-8'))
        assert {f['database'] for f in manifest['files'] if f.get('archiveListVerified')} == {'catalog','planning','published','identity','radar'}
        file = args.backup_manifest.parent / 'catalog.dump'
        assert digest(file) == next(f['sha256'] for f in manifest['files'] if f['database'] == 'catalog')
    script = prepare_sql(pairs_from_archive(ARCHIVE), args.apply)
    ctl = ['docker', 'exec', '-i', PREVIEW+'-catalog-db-1', 'psql', '-XAtq', '-v', 'ON_ERROR_STOP=1', '-U', 'studyflow', '-d', 'catalog']
    out = subprocess.run(ctl, input=script.encode('utf-8'), stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False, timeout=160)
    if out.returncode:
        raise RuntimeError(out.stderr.decode('utf-8','replace'))
    print(out.stdout.decode().strip())
if __name__ == '__main__':
    main()
