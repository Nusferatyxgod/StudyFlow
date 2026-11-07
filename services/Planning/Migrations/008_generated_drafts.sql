CREATE TABLE workload_calculations (
    id uuid PRIMARY KEY,
    payload jsonb NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    applied boolean NOT NULL DEFAULT false
);
CREATE TABLE generated_drafts (
    id uuid PRIMARY KEY,
    calculation_id uuid NOT NULL UNIQUE REFERENCES workload_calculations(id),
    payload jsonb NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);
