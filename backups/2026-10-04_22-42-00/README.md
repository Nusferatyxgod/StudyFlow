# Полный бэкап StudyFlow от 04.10.2026 22:42 (Москва)

Обычная резервная копия без шифрования: catalog.dump, planning.dump, published.dump и identity.dump (pg_dump -Fc). Ключ не нужен. manifest.json содержит SHA-256 каждого дампа; restore-verification.json — проверенные количества записей.

06.10.2026 все четыре дампа восстановлены в основные Docker volumes проекта. Обычный docker compose up -d использует эти базы и сохраняет последующие изменения. Копии дампов остаются отдельно и не меняются при работе приложения.

Эта резервная копия входит в Git. Актуальный рабочий снимок хранится в database/current. Identity содержит пользователей и сеансы.

Восстановление: остановить web и четыре API, сохранить текущие базы, создать пустые БД catalog/planning/published/identity в соответствующих контейнерах PostgreSQL 17 и выполнить pg_restore --exit-on-error -U studyflow -d <database> <database.dump>. Затем запустить docker compose up -d. Восстановление заменяет текущие данные; обычный запуск его не выполняет.
