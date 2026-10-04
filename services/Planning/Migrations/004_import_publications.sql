-- Предпросмотр публикации хранит неизменный результат и обе исходные версии.
CREATE TABLE import_publication_plans (
 id uuid PRIMARY KEY,
 draft_id uuid NOT NULL REFERENCES imported_drafts(id),
 payload jsonb NOT NULL,
 publication_revision bigint REFERENCES publications(revision),
 created_at timestamptz NOT NULL DEFAULT now()
);
