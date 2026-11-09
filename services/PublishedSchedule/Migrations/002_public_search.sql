-- Индекс публичного поиска — производная от единственного опубликованного снимка.
-- Старый снимок не изменяется; миграция заполняет индекс из его существующего JSON.
CREATE TABLE public_search_lessons (
    id integer PRIMARY KEY,
    date_value text NOT NULL,
    starts_at text NOT NULL,
    subject text NOT NULL,
    teacher text NOT NULL,
    room text NOT NULL,
    group_names text[] NOT NULL,
    payload jsonb NOT NULL
);
CREATE INDEX public_search_lessons_order ON public_search_lessons(date_value, starts_at, id);
CREATE TABLE public_search_resources (
    kind text NOT NULL,
    name text NOT NULL,
    lesson_id integer NOT NULL REFERENCES public_search_lessons(id) ON DELETE CASCADE,
    PRIMARY KEY (kind, name, lesson_id)
);
CREATE INDEX public_search_resources_lesson ON public_search_resources(lesson_id);
CREATE TABLE public_search_groups (name text PRIMARY KEY);

CREATE FUNCTION replace_public_search_projection(snapshot jsonb) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    DELETE FROM public_search_resources;
    DELETE FROM public_search_lessons;
    DELETE FROM public_search_groups;
    INSERT INTO public_search_lessons(id,date_value,starts_at,subject,teacher,room,group_names,payload)
    SELECT (lesson->>'id')::integer, lesson->>'date', lesson->>'startsAt', lesson->>'subject',
           lesson->>'teacher', lesson->>'room',
           CASE WHEN jsonb_typeof(lesson->'participants') = 'array'
                THEN ARRAY(SELECT participant->>'group' FROM jsonb_array_elements(lesson->'participants') participant)
                ELSE ARRAY[lesson->>'group'] END,
           lesson
    FROM jsonb_array_elements(snapshot->'lessons') lesson;
    INSERT INTO public_search_resources(kind,name,lesson_id)
    SELECT DISTINCT 'groups', group_name, id FROM public_search_lessons CROSS JOIN LATERAL unnest(group_names) group_name
    UNION
    SELECT 'teachers', teacher, id FROM public_search_lessons
    UNION
    SELECT 'rooms', room, id FROM public_search_lessons;
    INSERT INTO public_search_groups(name)
    SELECT DISTINCT name FROM (
        SELECT group_name AS name FROM public_search_lessons CROSS JOIN LATERAL unnest(group_names) group_name
        UNION ALL
        SELECT value AS name FROM jsonb_array_elements_text(CASE WHEN jsonb_typeof(snapshot->'groups') = 'array' THEN snapshot->'groups' ELSE '[]'::jsonb END)
    ) groups WHERE name IS NOT NULL AND name <> '';
END $$;
SELECT replace_public_search_projection(payload) FROM public_snapshot WHERE singleton=true;
