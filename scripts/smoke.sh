#!/usr/bin/env bash
set -euo pipefail
for attempt in $(seq 1 60); do
  if curl -fsS --max-time 5 http://localhost:5103/health/ready >/dev/null && curl -fsS --max-time 5 http://localhost:5101/health/ready >/dev/null && curl -fsS --max-time 5 http://localhost:5104/health/ready >/dev/null && curl -fsS --max-time 5 http://localhost:5102/health/ready >/dev/null; then break; fi
  if docker compose ps --status exited --services | grep -qE '^(catalog|published|planning|identity)$'; then
    echo 'An API container exited before readiness.' >&2
    exit 1
  fi
  sleep 2
done
curl -fsS http://localhost:5103/health/ready >/dev/null
# This is a disposable CI stack. Independent suites all log in through one
# proxy address; give each its own in-memory rate-limit window. Keep users,
# sessions, databases and the real rate limits unchanged.
smoke_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
with_fresh_identity() {
  (cd "$smoke_root" && docker compose restart identity)
  local attempt
  for attempt in $(seq 1 30); do
    if curl -fsS --max-time 2 http://localhost:5104/health/ready >/dev/null; then
      "$@"
      return
    fi
    sleep 1
  done
  echo 'Identity did not become ready after restart for smoke tests.' >&2
  return 1
}
with_fresh_identity python3 scripts/catalog_check.py
with_fresh_identity python3 scripts/subject_teachers_check.py
curl -fsS http://localhost:8080/ >/dev/null
curl -fsS http://localhost:8080/api/public/groups | python3 -c 'import json,sys; assert "ИС-21" in json.load(sys.stdin)'
curl -fsS --get --data-urlencode 'group=ИС-21' http://localhost:8080/api/public/schedule | python3 -c 'import json,sys; assert len(json.load(sys.stdin)) == 2'
curl -fsS --get --data-urlencode 'group=UNKNOWN' http://localhost:8080/api/public/schedule | python3 -c 'import json,sys; assert json.load(sys.stdin) == []'
(cd frontend && with_fresh_identity npm run test:e2e)
(cd frontend && RUN_ROOM_PRIORITY_TEST=1 with_fresh_identity npm run test:e2e -- tests/room-type-priority.spec.ts)
with_fresh_identity python3 scripts/planning_check.py
with_fresh_identity python3 scripts/import_check.py
with_fresh_identity python3 scripts/json_import_check.py
with_fresh_identity python3 scripts/catalog_import_check.py
with_fresh_identity python3 scripts/characteristics_check.py
with_fresh_identity python3 scripts/publication_check.py
with_fresh_identity python3 scripts/imported_resources_check.py
(cd frontend && RUN_PUBLICATION_TEST=1 with_fresh_identity npm run test:e2e -- tests/publication.spec.ts tests/public-search.spec.ts)
with_fresh_identity python3 scripts/resource_catalog_check.py
with_fresh_identity python3 scripts/global_occupancy_check.py
(cd frontend && RUN_GLOBAL_OCCUPANCY_TEST=1 with_fresh_identity npm run test:e2e -- tests/global-occupancy.spec.ts)
with_fresh_identity python3 scripts/batch_occupancy_check.py
(cd frontend && RUN_BATCH_OCCUPANCY_TEST=1 with_fresh_identity npm run test:e2e -- tests/batch-occupancy.spec.ts)
with_fresh_identity python3 scripts/generated_publication_check.py
with_fresh_identity python3 scripts/excel_schedule_check.py
docker compose stop identity
code=$(curl -sS -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $(printf 'A%.0s' {1..64})" http://localhost:5101/api/catalog/rooms)
test "$code" = 503
code=$(curl -sS -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $(printf 'A%.0s' {1..64})" http://localhost:5102/api/planning/lessons)
test "$code" = 503
docker compose stop catalog planning
curl -fsS --get --data-urlencode 'group=ИС-21' http://localhost:8080/api/public/schedule | python3 -c 'import json,sys; assert len(json.load(sys.stdin)) == 2'
curl -fsS --get --data-urlencode 'kind=teachers' --data-urlencode 'q=Иванова' http://localhost:8080/api/public/search | python3 -c 'import json,sys; assert json.load(sys.stdin)["total"] > 0'

