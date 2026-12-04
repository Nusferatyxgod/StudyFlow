CREATE TABLE radar_assignments (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    teacher_id integer NOT NULL CHECK (teacher_id > 0),
    teacher_login text NOT NULL,
    teacher_name text NOT NULL CHECK (char_length(teacher_name) BETWEEN 1 AND 80),
    group_name text NOT NULL CHECK (char_length(group_name) BETWEEN 1 AND 150),
    subject text NOT NULL CHECK (char_length(subject) BETWEEN 1 AND 80),
    title text NOT NULL CHECK (char_length(title) BETWEEN 1 AND 120),
    instructions text NOT NULL CHECK (char_length(instructions) <= 1200),
    due_date date NOT NULL,
    estimated_minutes integer NOT NULL CHECK (estimated_minutes BETWEEN 5 AND 480)
);
CREATE INDEX radar_assignments_group_due ON radar_assignments (group_name, due_date, id);
CREATE INDEX radar_assignments_owner_due ON radar_assignments (teacher_id, teacher_login, due_date, id);
