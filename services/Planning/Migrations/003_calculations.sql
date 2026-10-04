CREATE TABLE draft_calculations (
    id uuid PRIMARY KEY,
    draft_id uuid NOT NULL REFERENCES imported_drafts(id),
    payload jsonb NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);
