ALTER TABLE radar_assignments ADD COLUMN submission_mode text NOT NULL DEFAULT 'in_person'
    CHECK (submission_mode IN ('in_person','file'));

CREATE TABLE radar_assignment_submissions (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    assignment_id integer NOT NULL REFERENCES radar_assignments(id) ON DELETE CASCADE,
    student_id integer NOT NULL CHECK (student_id > 0),
    student_login text NOT NULL,
    student_name text NOT NULL,
    file_name text NOT NULL CHECK (char_length(file_name) BETWEEN 1 AND 160),
    file_data bytea NOT NULL CHECK (octet_length(file_data) BETWEEN 1 AND 5242880),
    submitted_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    UNIQUE (assignment_id,student_id,student_login)
);
