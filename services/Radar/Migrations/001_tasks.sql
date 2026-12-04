CREATE TABLE radar_tasks (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    owner_id integer NOT NULL CHECK (owner_id > 0),
    title text NOT NULL CHECK (char_length(title) BETWEEN 1 AND 120),
    subject text NOT NULL DEFAULT '' CHECK (char_length(subject) <= 80),
    due_date date NOT NULL CHECK (due_date BETWEEN DATE '2000-01-01' AND DATE '2100-12-31'),
    completed boolean NOT NULL DEFAULT false
);

CREATE INDEX radar_tasks_owner_order ON radar_tasks (owner_id, completed, due_date, id);
