-- The whole snapshot is streamed as JSON; keep the indexed per-lesson payloads as JSONB.
-- Avoid building a second full binary object graph merely to retain the transport snapshot.
ALTER TABLE public_snapshot ADD COLUMN notice text, ADD COLUMN notice_revision bigint;
UPDATE public_snapshot SET notice = payload->>'notice', notice_revision = revision;
ALTER TABLE public_snapshot ALTER COLUMN payload TYPE json USING payload::json;

-- A previous application binary can still publish after a rollback. Forward builds use staged rows.
CREATE FUNCTION replace_public_search_projection(snapshot json) RETURNS void LANGUAGE sql AS $$
    SELECT replace_public_search_projection(snapshot::jsonb);
$$;
