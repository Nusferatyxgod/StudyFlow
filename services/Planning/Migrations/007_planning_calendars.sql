CREATE TABLE planning_calendars (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    version integer NOT NULL DEFAULT 1,
    payload jsonb NOT NULL
);
