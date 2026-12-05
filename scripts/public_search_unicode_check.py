"""Public search contract against a fresh, disposable PostgreSQL 17 stand."""
import argparse
import ipaddress
import json
import os
import urllib.parse
import urllib.request

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--isolated-test", action="store_true", required=True)
parser.add_argument("--origin", default="http://127.0.0.1:5103")
args = parser.parse_args()
origin = urllib.parse.urlsplit(args.origin)
assert origin.scheme == "http" and ipaddress.ip_address(origin.hostname).is_loopback
client = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def call(path, body=None, method=None):
    headers = {"Content-Type": "application/json"}
    if body is not None:
        headers["X-Publish-Key"] = os.environ["PUBLICATION_KEY"]
    request = urllib.request.Request(args.origin.rstrip("/") + "/api/" + path,
            data=json.dumps(body).encode() if body is not None else None, headers=headers, method=method)
    with client.open(request, timeout=30) as response:
        return json.load(response)


def lesson(number, subject, **fields):
    return dict(id=number, subject=subject, group="ВИС 31", day="02.09.2030", date="2030-09-02",
                startsAt="09:00", endsAt="10:30", **(dict(teacher="Преподаватель", room="Аудитория") | fields))


def publish(revision, lessons):
    return call("internal/snapshot", dict(revision=revision, baseRevision=revision-1,
                timeZone="Europe/Moscow", lessons=lessons), method="PUT")


def matches(query, **fields):
    result = call("public/search?" + urllib.parse.urlencode(dict(kind="groups", q=query, **fields)))
    assert result["total"] == len(result["lessons"])
    return [l["id"] for l in result["lessons"]]


assert call("public/version")["revision"] == 0
assert matches("несуществующий-тестовый-маркер") == []
rows = [
    lesson(1, "ТеСт ДисципЛина"),
    lesson(2, "Ёлка и ёж"),
    lesson(3, "файл%точка"),
    lesson(4, "файл_точка"),
    lesson(5, "файл!точка"),
    lesson(6, "файлXточка"),
    lesson(7, "Граница", teacher="Ложный переход"),
    lesson(8, "Практика", participants=[dict(group="ВИС 31",subgroup=1),dict(group="ПотоК Ёж",subgroup=2)]),
    lesson(9, "Контроль разных полей", room="СЕВЕР"),
]
assert publish(1, rows)["revision"] == 1
assert all(matches(q) == [1] for q in ["тест дисциплина", "ТЕСТ ДИСЦИПЛИНА", "ТеСт ДисципЛина"])
assert matches("ёж") == [2,8] and matches("ЁЛКА") == [2]
assert matches("%") == [3] and matches("_") == [4] and matches("!") == [5]
assert matches("файл%точка") == [3] and matches("файл_точка") == [4] and matches("файл!точка") == [5]
assert matches("граница\nложный") == []
assert matches("поток ЁЖ") == [8] and matches("север") == [9]
assert matches("поток ЁЖ", resource="ПотоК Ёж", **{"from":"2030-09-02","to":"2030-09-02"}) == [8]
assert matches("поток ЁЖ", **{"from":"2030-09-03"}) == []
assert matches("") == list(range(1,10))

rows[0] = lesson(1, "ЗАМЕНА дисциплины")
assert publish(2, rows[0:8])["revision"] == 2
assert matches("тест дисциплина") == [] and matches("замена") == [1] and matches("север") == []
print("Cyrillic, literal SQL wildcards, participants, field boundaries, ordering, filters, and incremental publication: passed.")
