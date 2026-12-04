CREATE TABLE radar_assignment_progress (
    assignment_id integer NOT NULL REFERENCES radar_assignments(id) ON DELETE CASCADE,
    student_id integer NOT NULL CHECK (student_id > 0),
    student_login text NOT NULL,
    PRIMARY KEY (assignment_id, student_id, student_login)
);
