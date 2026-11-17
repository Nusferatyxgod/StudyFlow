CREATE TABLE calculation_jobs (
    id uuid PRIMARY KEY,
    status text NOT NULL CHECK (status IN ('queued','running','pausing','paused','completed','failed')),
    input jsonb NOT NULL,
    solver_seconds integer NOT NULL CHECK (solver_seconds BETWEEN 5 AND 1800),
    checkpoint jsonb,
    result jsonb,
    calculation_id uuid REFERENCES workload_calculations(id),
    phase text NOT NULL DEFAULT 'queued',
    placed integer NOT NULL DEFAULT 0,
    total integer NOT NULL,
    attempts integer NOT NULL DEFAULT 0,
    elapsed_ms bigint NOT NULL DEFAULT 0,
    lease_token uuid,
    lease_until timestamptz,
    error text,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX calculation_jobs_pending ON calculation_jobs(status, created_at)
    WHERE status IN ('queued','running','pausing');
