-- Index candidate matches only. Query validation still checks each field separately,
-- so text spanning two fields (including the separator) cannot become a match.
CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE COLLATION public_search_case_mapping (provider = builtin, locale = 'C.UTF-8');

CREATE FUNCTION public_search_fold(value text)
RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
RETURN lower(value COLLATE public_search_case_mapping);

CREATE FUNCTION public_search_fields(s text, t text, r text, groups text[])
RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
RETURN public_search_fold(s || E'\n' || t || E'\n' || r || E'\n' || array_to_string(groups, E'\n'));

CREATE INDEX public_search_terms_trgm ON public_search_lessons
    USING gin (public_search_fields(subject, teacher, room, group_names) gin_trgm_ops);
