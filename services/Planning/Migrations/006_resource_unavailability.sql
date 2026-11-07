CREATE TABLE resource_unavailability (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    version integer NOT NULL DEFAULT 1,
    payload jsonb NOT NULL
);
