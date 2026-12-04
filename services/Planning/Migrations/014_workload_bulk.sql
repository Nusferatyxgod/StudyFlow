ALTER TABLE planning_workload ADD COLUMN bulk_fingerprint text CHECK (bulk_fingerprint ~ '^[0-9A-F]{64}$');
CREATE UNIQUE INDEX planning_workload_bulk_fingerprint ON planning_workload(bulk_fingerprint) WHERE bulk_fingerprint IS NOT NULL;
