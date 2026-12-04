#!/usr/bin/env python3
"""Compare the two real Planning API modes. Use only a fresh disposable test stack."""
import argparse
import collections
import datetime as dt
import ipaddress
import json
import os
import time
import urllib.parse
import urllib.request

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--origin", default="http://127.0.0.1:8080")
parser.add_argument("--isolated-test", action="store_true", required=True)
parser.add_argument("--include-max", action="store_true")
args = parser.parse_args()
origin = urllib.parse.urlsplit(args.origin)
assert origin.scheme == "http" and ipaddress.ip_address(origin.hostname).is_loopback
client = urllib.request.build_opener(urllib.request.ProxyHandler({}))
token = None

def call(path, body=None, status=200):
    headers = {"Content-Type": "application/json"}
    if token: headers["Authorization"] = "Bearer " + token
    data = None if body is None else json.dumps(body).encode()
    with client.open(urllib.request.Request(args.origin.rstrip("/") + "/api/" + path, data=data, headers=headers), timeout=120) as r:
        assert r.status == status
        return json.load(r)

assert call("public/version")["revision"] == 0
token = call("auth/login", {"login": "dispatcher", "password": os.environ["DISPATCHER_PASSWORD"]})["token"]
assert not call("planning/workload")

def minimum(t):
    return int(t[:2]) * 60 + int(t[3:5])

def student_score(rows):
    by_day = collections.defaultdict(list)
    for p in rows:
        for member in p["participants"]:
            by_day[(member["groupId"], p["date"])].append((minimum(p["startsAt"]), minimum(p["endsAt"])))
    answer = dict(penalty=0, late=0, saturdays=0, windows=0, sixth=0, beyondSixth=0, worstDay=0)
    for (_, date), intervals in by_day.items():
        intervals.sort()
        late = sum(a >= 1065 for a, _ in intervals)
        sat = int(dt.date.fromisoformat(date).isoweekday() == 6)
        windows = sum(b[0] - a[1] >= 45 for a, b in zip(intervals, intervals[1:]))
        long = int(len(intervals) >= 6)
        extra = max(0, len(intervals) - 6)
        penalty = 5 * late + 8 * sat + 2 * windows + 6 * long + 12 * extra
        for key, value in zip(("penalty", "late", "saturdays", "windows", "sixth", "beyondSixth"), (penalty, late, sat, windows, long, extra)):
            answer[key] += value
        answer["worstDay"] = max(answer["worstDay"], penalty)
    return answer

def run(name, total, groups, teachers, rooms, days, daily, pc_rooms, weeks=4, block=False):
    first = dt.date(2026, 9, 7)
    last = first + dt.timedelta(days=7 * weeks - 1)
    def catalog(kind, i, **kw):
        return call("catalog/" + kind, {"name": f"quality-{name}-{kind}-{i:03}", **kw}, 201)["id"]
    general = catalog("equipment", 1)
    pcs = catalog("equipment", 2)
    subject = catalog("subjects", 1)
    staff = [catalog("teachers", i, subjectIds=[subject]) for i in range(teachers)]
    group_ids = [catalog("groups", i, studentCount=30) for i in range(groups)]
    capacities = {}
    room_ids_with_pc = set()
    for i in range(rooms + 1):
        cap = 29 if i == rooms else 30
        equipped = i < pc_rooms or i == rooms
        room = catalog("rooms", i, capacity=cap, equipmentIds=[general, pcs] if equipped else [general], equipmentKnown=True)
        capacities[room] = cap
        if equipped: room_ids_with_pc.add(room)
    times = [("08:30", "10:05"), ("10:15", "11:50"), ("12:00", "13:35"), ("14:15", "15:50"),
             ("16:00", "17:35"), ("17:45", "19:20"), ("19:30", "21:05")][:daily]
    weekdays = list(range(1, days + 1))
    cal = call("planning/calendars", {"version": 0, "input": {"name": f"quality-{name}", "from": first.isoformat(), "to": last.isoformat(),
           "excludedDates": [], "slots": [{"weekday": d, "startsAt": a, "endsAt": b} for d in weekdays for a, b in times]}})
    if block:
        call("planning/unavailability", {"version": 0, "input": {"kind": "teachers", "resourceId": staff[0], "date": first.isoformat(),
             "startsAt": "08:30", "endsAt": "13:35", "reason": "Synthetic morning block", "until": last.isoformat(), "weekdays": [1, 2, 3]}})
    workloads = {}
    for i, g in enumerate(group_ids):
        n = total // groups + int(i < total % groups)
        for pc, amount in ((True, n // 2), (False, n - n // 2)):
            if not amount: continue
            targets = {(first + dt.timedelta(days=7 * w)).isoformat(): amount // weeks + int(w < amount % weeks) for w in range(weeks)}
            targets = {w: m for w, m in targets.items() if m}
            t = staff[i % teachers]
            load = call("planning/workload", {"version": 0, "input": {"kind": "Лабораторная", "subjectId": subject, "teacherIds": [t],
                 "participants": [{"groupId": g, "subgroup": 0}], "from": first.isoformat(), "to": last.isoformat(), "durationMinutes": 95,
                 "lessonCount": amount, "equipmentIds": [general, pcs] if pc else [general],
                 "weekTargets": [{"weekStart": w, "lessonCount": n} for w, n in targets.items()]}})
            workloads[load["id"]] = (t, g, pc, targets)
    def calculate(quality):
        start = time.monotonic()
        req = {"calendarId": cal["id"], "workloadIds": list(workloads), "balanceStudentDay": quality}
        if total <= 200 and len(workloads) <= 50:
            result = call("planning/workload-calculation/preview", req)
        else:
            api = "planning/calculation-jobs"
            job = call(api, {"calculation": req, "solverSeconds": 35}, 202)["id"]
            while time.monotonic() - start < 100:
                state = call(f"{api}/{job}")["status"]
                if state == "completed": break
                assert state not in {"failed", "cancelled", "stale"}, state
                time.sleep(.25)
            else: raise TimeoutError(name)
            result = call(f"{api}/{job}/result")
        elapsed = round(time.monotonic() - start, 3)
        seen = set()
        count = collections.Counter()
        for p in result["placed"]:
            date = dt.date.fromisoformat(p["date"])
            monday = (date - dt.timedelta(days=date.weekday())).isoformat()
            starts, ends = p["startsAt"][:5], p["endsAt"][:5]
            teacher, group, pc, targets = workloads[p["workloadId"]]
            assert p["teacherId"] == teacher and p["participants"] == [{"groupId": group, "subgroup": 0}]
            assert first <= date <= last and (starts, ends) in times and date.isoweekday() in weekdays
            assert capacities.get(p["roomId"], 0) >= 30 and (not pc or p["roomId"] in room_ids_with_pc)
            assert not (block and teacher == staff[0] and date.isoweekday() in (1, 2, 3) and starts < "13:35")
            count[p["workloadId"], monday] += 1
            assert count[p["workloadId"], monday] <= targets.get(monday, 0)
            for k, identity in (("t", teacher), ("g", group), ("r", p["roomId"])):
                match = date, starts, k, identity
                assert match not in seen, match
                seen.add(match)
        assert len(result["placed"]) + sum(x["count"] for x in result["unplaced"]) == total
        score = student_score(result["placed"])
        q = result.get("qualityReport")
        if quality and result["placed"]:
            assert q and q["after"] == score and score["penalty"] <= q["before"]["penalty"] and score["worstDay"] <= q["before"]["worstDay"], (name, q, score)
        return dict(placed=len(result["placed"]), seconds=elapsed, score=score, report=q)
    baseline, balanced = calculate(False), calculate(True)
    assert baseline["placed"] == balanced["placed"], (name, baseline, balanced)
    assert balanced["score"]["penalty"] <= baseline["score"]["penalty"], name
    print(json.dumps(dict(case=name, total=total, groups=groups, teachers=teachers, rooms=rooms, pcRooms=pc_rooms,
                          days=days, slotsPerDay=daily, weeks=weeks, block=block, baseline=baseline, balanced=balanced)), flush=True)
    return balanced["score"]["penalty"] < baseline["score"]["penalty"]

cases = [
    ("small", 64, 6, 6, 5, 6, 7, 3),
    ("medium", 240, 6, 6, 5, 6, 7, 3),
    ("groups", 240, 12, 6, 5, 6, 7, 3),
    ("teachers", 240, 6, 2, 5, 6, 7, 3),
    ("rooms", 240, 6, 6, 2, 6, 7, 1),
    ("slots", 240, 6, 6, 5, 5, 5, 3),
    ("equipment", 240, 6, 6, 5, 6, 7, 1),
    ("no-pc", 240, 6, 6, 5, 6, 7, 0),
    ("blocked", 240, 6, 6, 5, 6, 7, 3, 4, True),
    ("load1k", 1000, 20, 20, 14, 6, 7, 7, 5),
    ("load3k", 3000, 35, 25, 16, 6, 7, 7, 10),
]
if args.include_max: cases.append(("max10k", 10000, 100, 60, 35, 6, 7, 16, 12))
assert any(list(map(lambda case: run(*case), cases))), "No scenario improved."
assert call("public/version")["revision"] == 0
