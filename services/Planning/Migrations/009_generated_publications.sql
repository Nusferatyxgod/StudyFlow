CREATE TABLE generated_publication_plans (
    id uuid PRIMARY KEY,
    draft_id uuid NOT NULL REFERENCES generated_drafts(id) ON DELETE CASCADE,
    payload jsonb NOT NULL,
    publication_revision bigint REFERENCES publications(revision),
    created_at timestamptz NOT NULL DEFAULT now()
);
