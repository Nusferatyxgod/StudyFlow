"""Apply a reviewed room-only plan to the local DGTU preview, without replacing existing entries."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess

PROJECT = 'studyflow-preview-dac11cf'
PC_ID = 3

def tidy(state):
    out = {
        'capacity':state['capacity'],
        'roomType':state['roomType'],
        'equipmentKnown':state['equipmentKnown'],
        'equipmentIds':sorted(set(state['equipmentIds'])),
    }
    if type(out['equipmentKnown']) is not bool or any(type(i) is not int or i <= 0 for i in out['equipmentIds']):
        raise ValueError('Invalid equipment fields')
    if out['capacity'] is not None and (type(out['capacity']) is not int or out['capacity'] <= 0):
        raise ValueError('Invalid capacity')
    if out['roomType'] is not None and (not isinstance(out['roomType'],str) or not 1 <= len(out['roomType']) <= 150):
        raise ValueError('Invalid room type')
    return out

def room_changes(obj):
    result = []
    ids = set()
    for change in obj['changes']:
        rid = change.get('id',change.get('roomId'))
        if type(rid) is not int or rid <= 0 or rid in ids:
            raise ValueError('Missing or duplicate room id')
        ids.add(rid)
        before, after = tidy(change['before']), tidy(change['after'])
        if before == after:
            continue
        if before['roomType'] is not None and before['roomType'] != after['roomType']:
            raise ValueError(f'Cannot replace existing room type: {rid}')
        if before['capacity'] is not None and before['capacity'] != after['capacity']:
            raise ValueError(f'Cannot replace existing capacity: {rid}')
        if before['capacity'] is None and after['capacity'] not in (None,35,110):
            raise ValueError(f'Cannot insert an unapproved room capacity: {rid}')
        if before['equipmentKnown'] and (not after['equipmentKnown'] or after['equipmentIds'] != before['equipmentIds']):
            raise ValueError(f'Cannot replace known equipment list: {rid}')
        added = set(after['equipmentIds']) - set(before['equipmentIds'])
        removed = set(before['equipmentIds']) - set(after['equipmentIds'])
        if removed or (added and (added != {PC_ID} or not after['equipmentKnown'])) or (after['equipmentKnown'] and not before['equipmentKnown'] and PC_ID not in after['equipmentIds']):
            raise ValueError(f'Unexpected equipment list modification: {rid}')
        result.append({'id':rid,'old':before,'new':after})
    return result

def psql_sql(plan, apply):
    raw = json.dumps(plan,ensure_ascii=False,separators=(',',':')).encode().hex()
    return r"""BEGIN;
SET LOCAL lock_timeout='10s';
SET LOCAL statement_timeout='90s';
LOCK TABLE rooms, room_equipment, equipment, catalog_source_bindings IN SHARE ROW EXCLUSIVE MODE;
CREATE TEMP TABLE room_fill ON COMMIT DROP AS
SELECT * FROM jsonb_to_recordset(convert_from(decode('""" + raw + r"""','hex'),'utf8')::jsonb) AS x(id int, old jsonb, new jsonb);
DO $$ BEGIN
 IF (SELECT count(*) FROM catalog_source_bindings WHERE kind='rooms' AND namespace='dgtu-preview-2026-11-09') <> 881
 OR NOT EXISTS (SELECT 1 FROM equipment WHERE id=3 AND lower(name COLLATE "C.utf8")='пк')
 THEN RAISE EXCEPTION 'Wrong DGTU catalog or computer equipment'; END IF;
 IF EXISTS (
 SELECT 1 FROM room_fill f LEFT JOIN rooms r ON r.id=f.id
 WHERE r.id IS NULL OR NOT EXISTS (
   SELECT 1 FROM catalog_source_bindings b WHERE b.kind='rooms' AND b.namespace='dgtu-preview-2026-11-09' AND b.catalog_id=f.id)
 OR f.old IS DISTINCT FROM jsonb_build_object('capacity', r.capacity, 'roomType', r.room_type, 'equipmentKnown',r.equipment_known,
   'equipmentIds', to_jsonb(ARRAY(SELECT equipment_id FROM room_equipment e WHERE e.room_id=r.id ORDER BY equipment_id))))
 THEN RAISE EXCEPTION 'Catalog changed since room preview'; END IF;
END $$;
UPDATE rooms r
 SET capacity=(f.new->>'capacity')::int, room_type=f.new->>'roomType', equipment_known=(f.new->>'equipmentKnown')::boolean
 FROM room_fill f WHERE f.id=r.id;
INSERT INTO room_equipment(room_id,equipment_id)
 SELECT f.id,(item::text)::int FROM room_fill f CROSS JOIN LATERAL jsonb_array_elements(f.new->'equipmentIds') AS a(item)
 ON CONFLICT DO NOTHING;
DO $$ BEGIN
 IF EXISTS (
 SELECT 1 FROM room_fill f JOIN rooms r ON r.id=f.id
 WHERE f.new IS DISTINCT FROM jsonb_build_object('capacity',r.capacity,'roomType',r.room_type,'equipmentKnown',r.equipment_known,
   'equipmentIds',to_jsonb(ARRAY(SELECT equipment_id FROM room_equipment e WHERE e.room_id=r.id ORDER BY equipment_id))))
 THEN RAISE EXCEPTION 'Room state verification failed'; END IF;
END $$;
SELECT json_build_object('updatedRooms',(SELECT count(*) FROM room_fill),
 'capacitySet',(SELECT count(*) FROM room_fill WHERE old->>'capacity' IS NULL AND new->>'capacity' IS NOT NULL),
 'typeSet',(SELECT count(*) FROM room_fill WHERE old->>'roomType' IS NULL AND new->>'roomType' IS NOT NULL),
 'pcRooms',(SELECT count(*) FROM room_equipment WHERE equipment_id=3),
 'allRooms',(SELECT count(*) FROM rooms),'roomsWithCapacity',(SELECT count(capacity) FROM rooms),
 'roomsWithType',(SELECT count(room_type) FROM rooms));
""" + ('COMMIT;\n' if apply else 'ROLLBACK;\n')

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('plan',type=Path)
    p.add_argument('--apply',action='store_true')
    p.add_argument('--backup-manifest',type=Path)
    args=p.parse_args()
    if args.apply:
        if not args.backup_manifest:
            p.error('Applying requires --backup-manifest')
        manifest=json.loads(args.backup_manifest.read_text(encoding='utf-8-sig'))
        file=args.backup_manifest.parent/'catalog.dump'
        if hashlib.sha256(file.read_bytes()).hexdigest() != next(f['sha256'] for f in manifest['files'] if f['database']=='catalog' and f['archiveListVerified']):
            raise ValueError('Catalog backup failed integrity check')
    script=psql_sql(room_changes(json.loads(args.plan.read_text(encoding='utf-8-sig'))),args.apply)
    command=['docker','exec','-i',PROJECT+'-catalog-db-1','psql','-XAtq','-v','ON_ERROR_STOP=1','-U','studyflow','-d','catalog']
    proc=subprocess.run(command,input=script.encode(),capture_output=True,timeout=140)
    if proc.returncode:
        raise RuntimeError(proc.stderr.decode('utf-8','replace'))
    print(proc.stdout.decode().strip())
if __name__=='__main__':
    main()
