-- Неизвестные характеристики не заменяются демонстрационными значениями.
ALTER TABLE rooms ALTER COLUMN capacity DROP NOT NULL;
ALTER TABLE rooms ALTER COLUMN room_type DROP NOT NULL;
ALTER TABLE rooms ADD COLUMN equipment_known boolean NOT NULL DEFAULT true;
ALTER TABLE student_groups ALTER COLUMN student_count DROP NOT NULL;
ALTER TABLE subjects ALTER COLUMN code DROP NOT NULL;
CREATE TABLE catalog_source_bindings (
 namespace text NOT NULL,
 kind text NOT NULL,
 external_id text NOT NULL,
 catalog_id integer NOT NULL,
 original jsonb NOT NULL,
 PRIMARY KEY(namespace,kind,external_id)
);
CREATE TABLE catalog_import_plans (
 id uuid PRIMARY KEY,
 payload jsonb NOT NULL,
 archive bytea NOT NULL,
 applied boolean NOT NULL DEFAULT false,
 created_at timestamptz NOT NULL DEFAULT now()
);
