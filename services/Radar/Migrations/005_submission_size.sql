ALTER TABLE radar_assignment_submissions
    DROP CONSTRAINT radar_assignment_submissions_file_data_check,
    ADD CONSTRAINT radar_assignment_submissions_file_data_check
        CHECK (octet_length(file_data) BETWEEN 1 AND 52428800);
