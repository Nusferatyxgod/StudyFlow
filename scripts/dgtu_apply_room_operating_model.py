"""Apply a reviewed operating model for all DGTU rooms, not a physical inventory."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess

from dgtu_apply_room_plan import PROJECT, tidy

ROOM_TYPES = {'Компьютерная','Лаборатория','Лекционная','Практическая','Смешанная','Спортивная','Универсальная'}

EQUIPMENT_CATEGORIES = {
    'Химическое оборудование',
    'Биологическое лабораторное оборудование',
    'Электротехническое и электронное оборудование',
    'Физическое лабораторное оборудование',
    'Оборудование для испытаний материалов',
    'Машиностроительное оборудование',
    'Геодезическое оборудование',
    'Лабораторное оборудование для строительства',
    'Оборудование для пищевых технологий',
    'Агротехническое оборудование',
    'Чертёжное оснащение',
    'Измерительное лабораторное оборудование',
    'Спортивный инвентарь',
    'Базовое оснащение',
}

def normalize_changes(phase1, phase2):
    original={r['id']:tidy(r['before']) for r in phase1['allRooms']}
    floor={r['id']:tidy(r['after']) for r in phase1['allRooms']}
    if len(original) != 881:
        raise ValueError('Phase 1 must list all 881 rooms')
    changes={}
    for r in phase2['changes']:
        rid=r.get('id',r.get('roomId'))
        if type(rid) is not int or rid in changes or rid not in floor:
            raise ValueError('Unknown or repeated room ID')
        before,after=tidy(r['before']),tidy(r['after'])
        if before != floor[rid]:
            raise ValueError(f'Unexpected phase 1 state at {rid}')
        fixed=original[rid]
        if fixed['roomType'] is not None and after['roomType'] != fixed['roomType']:
            raise ValueError(f'Cannot overwrite manually set room type: {rid}')
        if fixed['capacity'] is not None and after['capacity'] != fixed['capacity']:
            raise ValueError(f'Cannot overwrite manually set room capacity: {rid}')
        if after['roomType'] not in ROOM_TYPES or (fixed['capacity'] is None and after['capacity'] != (110 if after['roomType']=='Лекционная' else 35)):
            raise ValueError(f'Wrong operating type or capacity: {rid}')
        old_ids=set(before['equipmentIds'])
        ids=set(after['equipmentIds'])
        names=r.get('equipmentNamesToAdd',[])
        if not isinstance(names,list) or any(not isinstance(n,str) or n not in EQUIPMENT_CATEGORIES for n in names):
            raise ValueError(f'Invalid equipment name: {rid}')
        if not old_ids <= ids or not ids <= old_ids | {3} or (fixed['equipmentKnown'] and (names or ids != old_ids)):
            raise ValueError(f'Cannot replace old or manually known inventory: {rid}')
        if not after['equipmentKnown'] or not (ids or names):
            raise ValueError(f'Room lacks an operating equipment profile: {rid}')
        changes[rid]={'id':rid,'old':before,'new':after,'names':sorted(set(names))}
    all_final={rid:row for rid,row in floor.items() if rid not in changes}
    if any(not row['equipmentKnown'] or not row['equipmentIds'] or row['capacity'] is None or row['roomType'] not in ROOM_TYPES for row in all_final.values()):
        raise ValueError('Phase 2 left gaps in the catalogue')
    if len({n for row in changes.values() for n in row['names']})>24:
        raise ValueError('Unexpected number of new equipment categories')
    return list(changes.values())

def commands(plan, apply):
    raw=json.dumps(plan,ensure_ascii=False,separators=(',',':')).encode().hex()
    return r"""BEGIN;
SET LOCAL lock_timeout='10s';
SET LOCAL statement_timeout='90s';
LOCK TABLE rooms, room_equipment, equipment, catalog_source_bindings IN SHARE ROW EXCLUSIVE MODE;
CREATE TEMP TABLE operating_rooms ON COMMIT DROP AS
SELECT * FROM jsonb_to_recordset(convert_from(decode('""" + raw + r"""','hex'),'utf8')::jsonb) AS x(id int, old jsonb, new jsonb, names jsonb);
CREATE TEMP TABLE archive_rooms ON COMMIT DROP AS
SELECT distinct r.id FROM rooms r JOIN catalog_source_bindings b ON b.catalog_id=r.id
WHERE b.kind='rooms' AND b.namespace='dgtu-preview-2026-11-09';
DO $$ BEGIN
 IF (SELECT count(*) FROM archive_rooms) <> 881 OR NOT EXISTS(SELECT 1 FROM equipment WHERE id=3 AND lower(name COLLATE "C.utf8")='пк')
 THEN RAISE EXCEPTION 'Wrong complete DGTU catalog'; END IF;
 IF EXISTS(SELECT 1 FROM operating_rooms f LEFT JOIN rooms r ON r.id=f.id
 WHERE r.id IS NULL OR NOT EXISTS(SELECT 1 FROM archive_rooms a WHERE a.id=f.id)
 OR f.old IS DISTINCT FROM jsonb_build_object('capacity',r.capacity,'roomType',r.room_type,'equipmentKnown',r.equipment_known,
 'equipmentIds',to_jsonb(ARRAY(SELECT equipment_id FROM room_equipment e WHERE e.room_id=r.id ORDER BY equipment_id))))
 THEN RAISE EXCEPTION 'Catalogue changed since preview'; END IF;
END $$;
CREATE TEMP TABLE operating_equipment ON COMMIT DROP AS
SELECT DISTINCT value name FROM operating_rooms CROSS JOIN LATERAL jsonb_array_elements_text(names);
INSERT INTO equipment(name)
 SELECT e.name FROM operating_equipment e WHERE NOT EXISTS(SELECT 1 FROM equipment a WHERE lower(a.name COLLATE "C.utf8")=lower(e.name COLLATE "C.utf8"))
 ON CONFLICT DO NOTHING;
DO $$ BEGIN
 IF EXISTS(SELECT e.name FROM operating_equipment e JOIN equipment a ON lower(a.name COLLATE "C.utf8")=lower(e.name COLLATE "C.utf8") GROUP BY e.name HAVING count(*)<>1)
 THEN RAISE EXCEPTION 'Ambiguous equipment category'; END IF;
END $$;
UPDATE rooms r
 SET capacity=(f.new->>'capacity')::int, room_type=f.new->>'roomType', equipment_known=(f.new->>'equipmentKnown')::boolean
 FROM operating_rooms f WHERE f.id=r.id;
INSERT INTO room_equipment(room_id,equipment_id)
 SELECT f.id,item::int FROM operating_rooms f CROSS JOIN LATERAL jsonb_array_elements_text(f.new->'equipmentIds') AS a(item)
 UNION
 SELECT f.id,e.id FROM operating_rooms f CROSS JOIN LATERAL jsonb_array_elements_text(f.names) AS a(n)
 JOIN equipment e ON lower(e.name COLLATE "C.utf8")=lower(a.n COLLATE "C.utf8")
 ON CONFLICT DO NOTHING;
DO $$ BEGIN
 IF EXISTS(SELECT 1 FROM archive_rooms a JOIN rooms r ON r.id=a.id WHERE capacity IS NULL OR room_type IS NULL OR NOT equipment_known
 OR NOT EXISTS(SELECT 1 FROM room_equipment e WHERE e.room_id=a.id))
 THEN RAISE EXCEPTION 'Not all rooms have a usable operating model'; END IF;
END $$;
SELECT json_build_object('roomsUpdated',(SELECT count(*) FROM operating_rooms),'roomProfiles',(SELECT count(*) FROM archive_rooms),
'equipmentKinds',(SELECT count(*) FROM equipment),'pcRooms',(SELECT count(*) FROM room_equipment WHERE equipment_id=3),
'groupsOf30',(SELECT count(*) FROM student_groups WHERE student_count=30),'teacherSubjectLinks',(SELECT count(*) FROM teacher_subjects));
""" + ('COMMIT;\n' if apply else 'ROLLBACK;\n')

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('phase_one',type=Path)
    parser.add_argument('phase_two',type=Path)
    parser.add_argument('--apply',action='store_true')
    parser.add_argument('--backup-manifest',type=Path)
    args=parser.parse_args()
    if args.apply:
        if not args.backup_manifest:
            parser.error('--apply requires --backup-manifest')
        manifest=json.loads(args.backup_manifest.read_text(encoding='utf-8-sig'))
        file=args.backup_manifest.parent/'catalog.dump'
        if hashlib.sha256(file.read_bytes()).hexdigest()!=next(f['sha256'] for f in manifest['files'] if f['database']=='catalog' and f['archiveListVerified']):
            raise ValueError('Catalogue backup digest mismatch')
    p1,p2=(json.loads(p.read_text(encoding='utf-8-sig')) for p in (args.phase_one,args.phase_two))
    sql=commands(normalize_changes(p1,p2),args.apply)
    ctl=['docker','exec','-i',PROJECT+'-catalog-db-1','psql','-XAtq','-v','ON_ERROR_STOP=1','-U','studyflow','-d','catalog']
    out=subprocess.run(ctl,input=sql.encode(),capture_output=True,timeout=140)
    if out.returncode:
        raise RuntimeError(out.stderr.decode('utf-8','replace'))
    print(out.stdout.decode().strip())
if __name__=='__main__':
    main()
