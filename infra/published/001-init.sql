CREATE TABLE published_lessons (
 id integer PRIMARY KEY,
 group_name text NOT NULL,
 day_order integer NOT NULL CHECK (day_order BETWEEN 1 AND 7),
 day_label text NOT NULL,
 starts_at text NOT NULL,
 ends_at text NOT NULL,
 subject text NOT NULL,
 teacher text NOT NULL,
 room text NOT NULL
);
CREATE INDEX ON published_lessons (group_name, day_order, starts_at);
\set studyflow_clean_bootstrap false
\getenv studyflow_clean_bootstrap STUDYFLOW_CLEAN_BOOTSTRAP
\if :studyflow_clean_bootstrap
\else
INSERT INTO published_lessons VALUES
 (1, 'ИС-21', 1, 'Понедельник', '09:00', '10:30', 'Базы данных', 'Иванова А. В.', 'Лаборатория 305'),
 (2, 'ИС-21', 1, 'Понедельник', '10:45', '12:15', 'Математика', 'Петров И. С.', 'Аудитория 201'),
 (3, 'ИС-22', 2, 'Вторник', '09:00', '10:30', 'Программирование', 'Смирнов Д. А.', 'Лаборатория 305');
\endif
