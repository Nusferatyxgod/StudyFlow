-- Архив хранится без изменения байтов; импорт изолирован от ручного черновика и публикаций.
CREATE TABLE imported_drafts (
    id uuid PRIMARY KEY,
    archive_sha256 text NOT NULL UNIQUE,
    archive bytea NOT NULL,
    payload jsonb NOT NULL,
    name text NOT NULL,
    state text NOT NULL CHECK (state IN ('preview', 'draft')) DEFAULT 'preview',
    version integer NOT NULL DEFAULT 1,
    created_at timestamptz NOT NULL DEFAULT now()
);
