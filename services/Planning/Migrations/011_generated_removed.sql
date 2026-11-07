ALTER TABLE generated_drafts ADD COLUMN removed_payload jsonb NOT NULL DEFAULT '[]'::jsonb;
