CREATE TABLE lessons (
 id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 payload jsonb NOT NULL
);
CREATE TABLE publications (
 revision bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 payload jsonb NOT NULL,
 delivered boolean NOT NULL DEFAULT false,
 created_at timestamptz NOT NULL DEFAULT now()
);
