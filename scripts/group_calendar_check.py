"""Проверка календаря: только пустой локальный тестовый PublishedSchedule."""
import argparse
import datetime as dt
import ipaddress
import json
import os
import urllib.error
import urllib.parse
import urllib.request

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--isolated-test", action="store_true", required=True)
parser.add_argument("--origin", default="http://127.0.0.1:5103")
args = parser.parse_args()
origin = urllib.parse.urlsplit(args.origin)
if origin.scheme != "http" or not ipaddress.ip_address(origin.hostname).is_loopback or origin.path not in ("", "/"):
    raise SystemExit("Требуется локальный изолированный PublishedSchedule")
api = args.origin.rstrip("/") + "/api/"
client = urllib.request.build_opener(urllib.request.ProxyHandler({}))
group = "ВИС + 31&2"
calendar = api + "public/schedule.ics?" + urllib.parse.urlencode({"group": group})
today = dt.datetime.now(dt.timezone(dt.timedelta(hours=3))).date()


def publish(revision, lessons):
    payload = dict(revision=revision, baseRevision=revision-1, timeZone="Europe/Moscow", lessons=lessons)
    request = urllib.request.Request(api + "internal/snapshot", method="PUT",
        headers={"X-Publish-Key": os.environ["PUBLICATION_KEY"], "Content-Type": "application/json"},
        data=json.dumps(payload).encode())
    with client.open(request, timeout=30) as response:
        assert json.load(response)["revision"] == revision


def rejected(url, status, headers=None):
    try:
        client.open(urllib.request.Request(url, headers=headers or {}), timeout=10).close()
    except urllib.error.HTTPError as error:
        assert error.code == status, error.code
        return
    raise AssertionError(f"Expected HTTP {status}")


def read(etag=None):
    request = urllib.request.Request(calendar, headers={"If-None-Match": etag} if etag else {})
    with client.open(request, timeout=10) as response:
        assert response.headers.get_content_type() == "text/calendar"
        data = response.read()
        assert data.startswith(b"BEGIN:VCALENDAR\r\n") and data.endswith(b"END:VCALENDAR\r\n")
        assert b"\n" not in data.replace(b"\r\n", b"") and b"\r" not in data.replace(b"\r\n", b"")
        for line in data.split(b"\r\n"):
            assert len(line) <= 75
            line.decode("utf-8")
        return data.replace(b"\r\n ", b"").decode("utf-8").split("\r\n"), response.headers["ETag"]


with client.open(api + "public/version", timeout=10) as response:
    if json.load(response)["revision"] != 0:
        raise SystemExit("В этом сервисе уже есть публикация. Проверка остановлена до записи.")
rejected(calendar, 404)
rejected(api + "public/schedule.ics", 400)
rejected(calendar + "&group=other", 400)
title = "Практика по моделированию " * 3 + "🧩"
lesson = dict(id=44, date=today.isoformat(), day="Сегодня", startsAt="00:30", endsAt="01:55",
              group="Другая", participants=[dict(group="Другая", subgroup=1), dict(group=group, subgroup=2)],
              teacher="ФИО", originKey="private-id", room="А, Б; В\\Г\r\nПродолжение", subject=title)
other = [
    dict(lesson, id=1, participants=[dict(group="Другая", subgroup=1)]),
    dict(lesson, id=2, replacementStatus="cancelled"),
    dict(lesson, id=3, date=(today - dt.timedelta(days=31)).isoformat()),
    dict(lesson, id=4, date=(today + dt.timedelta(days=366)).isoformat()),
]
publish(1, [lesson, *other])
first, etag = read()
assert etag and first.count("BEGIN:VEVENT") == 1
rejected(calendar, 304, {"If-None-Match": etag})
assert "SUMMARY:" + title in first
assert r"LOCATION:А\, Б\; В\\Г\nПродолжение" in first
assert "DESCRIPTION:" + group + r"\nПодгруппа: 2" in first
assert not any(item in "\n".join(first) for item in ["Другая", "ФИО", "private-id"])
assert f"DTSTART:{today-dt.timedelta(days=1):%Y%m%d}T213000Z" in first
uid = next(line for line in first if line.startswith("UID:"))
old = {key: lesson[key] for key in ("date", "startsAt", "endsAt")}
publish(2, [dict(lesson, startsAt="12:00", endsAt="13:35", movedFrom=old), *other])
second, changed = read(etag)
assert changed != etag and [line for line in second if line.startswith("UID:")] == [uid]
assert f"DTSTART:{today:%Y%m%d}T090000Z" in second and f"DTEND:{today:%Y%m%d}T103500Z" in second
assert any("Перенос:" in line for line in second)
publish(3, other)
assert "BEGIN:VEVENT" not in read(changed)[0]
print("Group calendar: access, filtering, UTF-8/CRLF, escaping, UTC, ETag, move and cancellation passed.")
