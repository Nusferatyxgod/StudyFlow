#!/usr/bin/env bash
set -euo pipefail
for attempt in $(seq 1 60); do
  if curl -fsS --max-time 5 http://localhost:5103/health/ready >/dev/null && curl -fsS --max-time 5 http://localhost:5101/health/ready >/dev/null; then break; fi
  if docker compose ps --status exited --services | grep -qE '^(catalog|published|planning|identity)$'; then
    echo 'An API container exited before readiness.' >&2
    exit 1
  fi
  sleep 2
done
curl -fsS http://localhost:5103/health/ready >/dev/null
curl -fsS http://localhost:5101/api/catalog/rooms | python3 -c 'import json,sys; assert len(json.load(sys.stdin)) == 3'
curl -fsS http://localhost:8080/ >/dev/null
curl -fsS http://localhost:8080/api/public/groups | python3 -c 'import json,sys; assert "ИС-21" in json.load(sys.stdin)'
curl -fsS --get --data-urlencode 'group=ИС-21' http://localhost:8080/api/public/schedule | python3 -c 'import json,sys; assert len(json.load(sys.stdin)) == 2'
curl -fsS --get --data-urlencode 'group=UNKNOWN' http://localhost:8080/api/public/schedule | python3 -c 'import json,sys; assert json.load(sys.stdin) == []'
docker compose stop catalog planning identity
curl -fsS --get --data-urlencode 'group=ИС-21' http://localhost:8080/api/public/schedule | python3 -c 'import json,sys; assert len(json.load(sys.stdin)) == 2'
