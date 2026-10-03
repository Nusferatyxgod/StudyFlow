CREATE TABLE rooms (
 id integer PRIMARY KEY,
 name text NOT NULL UNIQUE,
 capacity integer NOT NULL CHECK (capacity > 0),
 room_type text NOT NULL
);
INSERT INTO rooms VALUES (1, 'Аудитория 201', 30, 'Лекционная'), (2, 'Лаборатория 305', 20, 'Компьютерная'), (3, 'Аудитория 101', 60, 'Лекционная');
