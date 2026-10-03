# StudyFlow

Учебный веб-сервис составления расписания для вузов и колледжей. Это начальный каркас, а не готовая система.

**Стек:** React + TypeScript, ASP.NET Core (.NET 10), PostgreSQL 17, Docker Compose.

## Что работает в каркасе

- Чтение трёх вымышленных аудиторий из Catalog.
- Просмотр демонстрационных занятий двух групп через PublishedSchedule и отдельную БД.
- Интерфейс на русском: выбор группы, загрузка, сообщение об ошибке, повтор, крупный текст и клавиатурный фокус.
- Отдельные процессы Planning и Identity с `/health/live`; авторизация и алгоритм ещё не написаны.

## Запуск на компьютере

Установите Git и Docker Desktop с поддержкой Linux-контейнеров и Compose v2.

```sh
git clone https://github.com/Nusferatyxgod/StudyFlow.git
cd StudyFlow
cp .env.example .env
docker compose up --build -d
```

В PowerShell вместо `cp` можно использовать `Copy-Item .env.example .env`.
Откройте http://localhost:8080. Пароль в `.env.example` предназначен только для локальной демонстрации; `.env` не входит в Git. Подключения PostgreSQL не опубликованы на хосте. Порты приложения привязаны к localhost.

| Адрес | Назначение |
|---|---|
| http://localhost:5101/api/catalog/rooms | Тестовые аудитории |
| http://localhost:5103/api/public/groups | Группы |
| http://localhost:5103/api/public/schedule?group=ИС-21 | Расписание группы |
| http://localhost:5101/health/ready | Готовность Catalog и БД |
| http://localhost:5103/health/ready | Готовность PublishedSchedule и БД |
| http://localhost:5102/health/live | Процесс Planning |
| http://localhost:5104/health/live | Процесс Identity |

Контейнеры API могут запускаться позже nginx: при первом открытии дождитесь старта и нажмите «Повторить».

```sh
docker compose logs -f
docker compose down
```

Обычная остановка сохраняет данные в volumes. SQL-инициализация выполняется только на пустой БД; правки скрипта не обновляют существующие volumes. Для рабочей системы будут миграции.

## Проверки

```sh
cd frontend
npm ci
npm run build
npm run lint
```

С .NET SDK 10: `dotnet build services/Catalog/Catalog.csproj` (аналогично остальным сервисам). GitHub Actions проверяет все четыре проекта, интерфейс и сборку контейнеров; затем делает HTTP-проверку и останавливает Catalog, Planning и Identity, чтобы проверить независимость чтения.

## Структура и дальнейшая работа

`services/` — четыре сервиса; `frontend/` — интерфейс; `infra/` — демоданные; `docs/architecture.md` — границы и план. Следующий законченный сценарий: защищённое ручное создание занятия, проверка конфликтов и публикация. Автоматический расчёт и Deadline Radar остаются в плане.

Каркас предназначен для локального запуска. Публичное размещение потребует HTTPS, секретов, авторизации операций записи, резервных копий и проверки восстановления. Отдельные БД на одном компьютере не защищают от отказа компьютера.
