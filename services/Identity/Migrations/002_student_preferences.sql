CREATE TABLE student_preferences (
 user_id integer PRIMARY KEY REFERENCES users ON DELETE CASCADE,
 group_name text NOT NULL CHECK (char_length(group_name) BETWEEN 1 AND 150)
);
