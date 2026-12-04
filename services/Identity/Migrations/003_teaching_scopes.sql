CREATE TABLE teaching_scope_overrides (
    teacher_id integer PRIMARY KEY REFERENCES users ON DELETE CASCADE
);

CREATE TABLE teaching_scopes (
    teacher_id integer NOT NULL REFERENCES teaching_scope_overrides ON DELETE CASCADE,
    group_name text NOT NULL CHECK (char_length(group_name) BETWEEN 1 AND 150),
    subject text NOT NULL CHECK (char_length(subject) BETWEEN 1 AND 80),
    PRIMARY KEY (teacher_id, group_name, subject)
);
