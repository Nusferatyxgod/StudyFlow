CREATE TABLE public_snapshot (
 singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
 revision bigint NOT NULL,
 checksum text NOT NULL,
 payload jsonb NOT NULL,
 published_at timestamptz NOT NULL DEFAULT now()
);
