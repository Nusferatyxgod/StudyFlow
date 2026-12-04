ALTER TABLE calculation_jobs
    ADD COLUMN baseline_calculation_id uuid REFERENCES workload_calculations(id);
