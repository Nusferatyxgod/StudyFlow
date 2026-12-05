-- Materialise only staged rows, never extract the entire stored snapshot into another JSON graph.
-- The caller owns the transaction, COPY, and advisory publication lock.
CREATE FUNCTION apply_staged_public_search_projection(extra_groups text[]) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    CREATE UNIQUE INDEX ON pg_temp.incoming_public_lessons(id);
    ANALYZE pg_temp.incoming_public_lessons;
    CREATE TEMP TABLE changed_public_lessons ON COMMIT DROP AS
        SELECT incoming.id, incoming.payload
        FROM pg_temp.incoming_public_lessons incoming
        LEFT JOIN public_search_lessons old ON old.id=incoming.id
        WHERE old.id IS NULL OR old.payload IS DISTINCT FROM incoming.payload;
    CREATE UNIQUE INDEX ON pg_temp.changed_public_lessons(id);
    ANALYZE pg_temp.changed_public_lessons;

    DELETE FROM public_search_lessons old
    WHERE NOT EXISTS (SELECT 1 FROM pg_temp.incoming_public_lessons incoming WHERE incoming.id=old.id);
    DELETE FROM public_search_resources resource
    USING pg_temp.changed_public_lessons changed WHERE resource.lesson_id=changed.id;

    INSERT INTO public_search_lessons(id,date_value,starts_at,subject,teacher,room,group_names,payload)
    SELECT id, payload->>'date', payload->>'startsAt', payload->>'subject', payload->>'teacher', payload->>'room',
           CASE WHEN jsonb_typeof(payload->'participants') = 'array'
                THEN ARRAY(SELECT participant->>'group' FROM jsonb_array_elements(payload->'participants') participant)
                ELSE ARRAY[payload->>'group'] END, payload
    FROM pg_temp.changed_public_lessons WHERE true
    ON CONFLICT (id) DO UPDATE SET date_value=excluded.date_value, starts_at=excluded.starts_at,
        subject=excluded.subject, teacher=excluded.teacher, room=excluded.room,
        group_names=excluded.group_names, payload=excluded.payload;

    INSERT INTO public_search_resources(kind,name,lesson_id)
    SELECT DISTINCT 'groups', group_name, lesson.id
        FROM public_search_lessons lesson JOIN pg_temp.changed_public_lessons changed ON changed.id=lesson.id
        CROSS JOIN LATERAL unnest(lesson.group_names) group_name
    UNION
    SELECT 'teachers', lesson.teacher, lesson.id FROM public_search_lessons lesson JOIN pg_temp.changed_public_lessons changed ON changed.id=lesson.id
    UNION
    SELECT 'rooms', lesson.room, lesson.id FROM public_search_lessons lesson JOIN pg_temp.changed_public_lessons changed ON changed.id=lesson.id;

    DELETE FROM public_search_groups;
    INSERT INTO public_search_groups(name)
    SELECT DISTINCT name FROM (
        SELECT name FROM public_search_resources WHERE kind='groups'
        UNION ALL
        SELECT unnest(extra_groups) AS name
    ) groups WHERE name IS NOT NULL AND name <> '';
END $$;
