CREATE TABLE rooms (
 id integer PRIMARY KEY,
 name text NOT NULL UNIQUE,
 capacity integer NOT NULL CHECK (capacity > 0),
 room_type text NOT NULL
);
\set studyflow_clean_bootstrap false
\getenv studyflow_clean_bootstrap STUDYFLOW_CLEAN_BOOTSTRAP
\if :studyflow_clean_bootstrap
CREATE TABLE studyflow_clean_catalog_bootstrap (fresh_install boolean NOT NULL CHECK(fresh_install));
INSERT INTO studyflow_clean_catalog_bootstrap VALUES (true);
\else
INSERT INTO rooms VALUES (1, 'Аудитория 201', 30, 'Лекционная'), (2, 'Лаборатория 305', 20, 'Компьютерная'), (3, 'Аудитория 101', 60, 'Лекционная');
\endif
