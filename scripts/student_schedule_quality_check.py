#!/usr/bin/env python3
"""Compare the two real Planning API modes. Use only a fresh disposable test stack."""
import argparse
import collections
import datetime as dt
import ipaddress
import itertools
import random
import json
import os
import time
import urllib.error
import urllib.parse
import urllib.request

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--origin", default="http://127.0.0.1:8080")
parser.add_argument("--isolated-test", action="store_true", required=True)
parser.add_argument("--include-max", action="store_true")
parser.add_argument("--extended", action="store_true")
parser.add_argument("--only-targeted", action="store_true")
parser.add_argument("--large-reserve", action="store_true")
parser.add_argument("--oracle-grid", action="store_true")
parser.add_argument("--room-oracle-only", action="store_true")
parser.add_argument("--bulk-reserve-publication", action="store_true")
parser.add_argument("--archive-overlay", action="store_true",
                    help="Publish max test load on the standard archive, on a fresh isolated seeded stand")
parser.add_argument("--oversubscribed-large", action="store_true",
                    help="Verify partial 10,000-lesson calculation cannot be published")
args = parser.parse_args()
origin = urllib.parse.urlsplit(args.origin)
assert origin.scheme == "http" and ipaddress.ip_address(origin.hostname).is_loopback
client = urllib.request.build_opener(urllib.request.ProxyHandler({}))
token = None

def call(path, body=None, status=200, method=None):
    headers = {"Content-Type": "application/json"}
    if token: headers["Authorization"] = "Bearer " + token
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(args.origin.rstrip("/") + "/api/" + path, data=data, headers=headers, method=method)
    try:
        with client.open(req, timeout=120) as r:
            assert r.status == status
            return json.load(r)
    except urllib.error.HTTPError as error:
        if error.code == status:
            return json.load(error)
        raise

before_revision = call("public/version")["revision"]
if args.archive_overlay:
    assert before_revision == 1
    assert call("public/search?kind=groups&page=1")["total"] == 338628
elif args.oversubscribed_large and before_revision == 2:
    assert call("public/search?kind=groups&page=1")["total"] == 348628
else:
    assert before_revision == 0
token = call("auth/login", {"login": "dispatcher", "password": os.environ["DISPATCHER_PASSWORD"]})["token"]
assert args.oversubscribed_large or not call("planning/workload")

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

def run(name, total, groups, teachers, rooms, days, daily, pc_rooms, weeks=4, block=False, fallback=False, publish=False, partial_check=False):
    first = dt.date(2026, 9, 7)
    if args.archive_overlay:
        first = dt.date(2027, 9, 6)
    if partial_check:
        first = dt.date(2030, 9, 2)
    last = first + dt.timedelta(days=7 * weeks - 1)
    def catalog(kind, i, **kw):
        return call("catalog/" + kind, {"name": f"quality-{name}-{kind}-{i:03}", **kw}, 201)["id"]
    general = catalog("equipment", 1)
    pcs = PC_ID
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
    def calculate(quality, allow_reserve=False):
        start = time.monotonic()
        req = {"calendarId": cal["id"], "workloadIds": list(workloads), "balanceStudentDay": quality, "allowComputerRoomFallback": allow_reserve}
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
            assert capacities.get(p["roomId"], 0) >= 30
            assert bool(p.get("computerRoomFallback")) == (pc and p["roomId"] not in room_ids_with_pc)
            assert not p.get("computerRoomFallback") or allow_reserve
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
        if publish:
            assert allow_reserve and len(result["placed"]) == total and not result["unplaced"]
            timings = verify_bulk_publication(result, f"quality-{name}-subjects-001", exercise_guards=total == 402)
            print(json.dumps(dict(case=name, total=total, calculationSeconds=elapsed, **timings)),flush=True)
        if partial_check:
            limit = rooms * days * daily * weeks
            assert len(result["placed"]) == limit < total, (len(result["placed"]), limit, total)
            failed = call(f"planning/workload-calculation/{result['calculationId']}/apply", {}, 409)
            assert "частичный" in failed["message"].lower()
            assert call("public/version")["revision"] == before_revision
            print(json.dumps(dict(case=name, requested=total, placed=limit,
                                  unplaced=total-limit, physicalSlotLimit=limit, seconds=elapsed,
                                  partialDraftRejected=True, publicRevisionUnchanged=True)), flush=True)
        return dict(placed=len(result["placed"]), seconds=elapsed, score=score, report=q, fallback=result.get("fallbackReport"))
    if publish or partial_check:
        calculate(True, True)
        return
    baseline, balanced = calculate(False), calculate(True)
    assert baseline["placed"] == balanced["placed"], (name, baseline, balanced)
    assert balanced["score"]["penalty"] <= baseline["score"]["penalty"], name
    reserve = calculate(True, True) if fallback else None
    if reserve:
        assert reserve["placed"] >= balanced["placed"]
        if name in {"no-pc", "no-pc-3k", "no-pc-10k"}:
            assert reserve["placed"] == total and balanced["placed"] == sum(n // 2 + n % 2 for n in
                (total // groups + int(i < total % groups) for i in range(groups)))
            assert reserve["fallback"]["placed"] == total - balanced["placed"]
    print(json.dumps(dict(case=name, total=total, groups=groups, teachers=teachers, rooms=rooms, pcRooms=pc_rooms,
                          days=days, slotsPerDay=daily, weeks=weeks, block=block, baseline=baseline, balanced=balanced, reserve=reserve)), flush=True)
    return balanced["score"]["penalty"] < baseline["score"]["penalty"]

def verify_bulk_publication(result, subject_query, exercise_guards):
    placed = result["placed"]
    reserves = [r for r in placed if r.get("computerRoomFallback")]
    expected = len(reserves)
    assert expected == len(placed) // 2 and expected > 200
    previous = call("public/version")["revision"]
    start = time.monotonic()
    draft = call(f"planning/workload-calculation/{result['calculationId']}/apply", {})
    draft_time = round(time.monotonic() - start, 3)
    path = f"planning/generated-drafts/{draft['id']}"
    def preview(expected_count):
        plan = call(path + "/publication-preview", {})
        assert plan["computerReserveApprovalCount"] == expected_count
        return plan

    def endpoint(plan):
        return f"{path}/publication-plans/{plan['id']}/confirm"

    def bulk(plan, count, status=200):
        return call(endpoint(plan)+"-computer-reserve", {"expectedCount":count},status)

    start = time.monotonic()
    plan = preview(expected)
    preview_time = round(time.monotonic() - start, 3)
    assert plan["added"] == len(placed) and len(plan["exceptions"]) == expected
    assert all(len(e["reasons"]) == 1 and "компьютеров" in e["reasons"][0].lower() for e in plan["exceptions"])
    assert call(endpoint(plan), {}, 409)
    assert bulk(plan, expected - 1, 409)
    if exercise_guards:
        sample = reserves[0]
        holder = f"{path}/lessons/{sample['workloadId']}/{sample['number']}"
        def move(version, date):
            edit = {k:sample[k] for k in ("startsAt","endsAt","teacherId","roomId")}
            return call(holder, dict(edit, version=version,date=date,confirmConflicts=True), method="PUT")

        # A stale preview and a fresh plan mixing both exception types are rejected.
        draft_version = next(row["version"] for row in call("planning/generated-drafts") if row["id"] == draft["id"])
        changed = move(draft_version, "2027-01-03")
        assert changed["lesson"]["computerRoomFallback"] and changed["lesson"]["manualMoveWarnings"]
        assert bulk(plan, expected, 409)
        mixed = preview(0)
        assert any(len(row["reasons"]) > 1 for row in mixed["exceptions"])
        assert bulk(mixed, expected, 409)
        updated = move(changed["version"], sample["date"])
        assert not updated["lesson"].get("manualMoveWarnings")
        remove = call(holder+f"?version={updated['version']}",method="DELETE")
        assert bulk(preview(0), expected - 1, 409)
        call(holder+"/restore", {"version":remove["version"]},method="PUT")
        plan = preview(expected)
        block = call("planning/unavailability", {"version":0,"input":{
            "kind":"rooms","resourceId":sample["roomId"],"date":sample["date"],
            "startsAt":sample["startsAt"],"endsAt":sample["endsAt"],"reason":"Room closes after preview"}})
        denied = bulk(plan, expected, 409)
        assert "недоступна" in denied["message"], denied
        assert call("public/version")["revision"] == previous
        request = urllib.request.Request(args.origin+f"/api/planning/unavailability/{block['id']}?version=1",
            headers={"Authorization":"Bearer "+token},method="DELETE")
        with client.open(request,timeout=10) as response:
            assert response.status == 204

        # A conflicting move in a DIFFERENT draft must not be approved by this plan.
        spare = "2027-01-04"
        before_time = dict(startsAt=sample["startsAt"], endsAt=sample["endsAt"])
        cal = call("planning/calendars", {"version":0,"input":{"name":"Bulk reserve collision control",
            "from":spare,"to":spare,"excludedDates":[],"slots":[dict(weekday=1,**before_time)]}})["id"]
        work = call("planning/workload", {"version":0,"input":{"kind":"Лабораторная","subjectId":sample["subjectId"],
            "teacherIds":[sample["teacherId"]],"participants":sample["participants"],"from":spare,"to":spare,
            "durationMinutes":95,"lessonCount":1,"equipmentIds":[]}})["id"]
        other_result = call("planning/workload-calculation/preview", {"calendarId":cal,"workloadIds":[work]})
        assert len(other_result["placed"]) == 1
        other = call(f"planning/workload-calculation/{other_result['calculationId']}/apply", {})["id"]
        another = next(row for row in call("planning/generated-drafts") if row["id"] == other)
        row = another["lessons"][0]
        moved = call(f"planning/generated-drafts/{other}/lessons/{work}/1",dict(before_time,
            version=another["version"],date=sample["date"],teacherId=row["teacherId"],roomId=row["roomId"],confirmConflicts=True),method="PUT")
        assert any("ересечение" in message for message in moved["lesson"]["manualMoveWarnings"])
        conflict = bulk(plan,expected,409)
        assert "ересечение" in conflict["message"],conflict
        assert call("public/version")["revision"] == previous
        request = urllib.request.Request(args.origin+f"/api/planning/generated-drafts/{other}",
            headers={"Authorization":"Bearer "+token},method="DELETE")
        with client.open(request,timeout=10) as response:
            assert response.status == 204

    assert call("public/version")["revision"] == previous
    start = time.monotonic()
    published = bulk(plan,expected)
    elapsed = round(time.monotonic()-start,3)
    assert published["revision"] > previous
    assert bulk(plan,expected)["revision"] == published["revision"]
    visible, unique = 0, set()
    dates = [row["date"] for row in placed]
    query = urllib.parse.urlencode({"kind":"groups","q":subject_query,"from":min(dates),"to":max(dates)})
    for page in range(1,(len(placed)+49)//50+1):
        info = call(f"public/search?{query}&page={page}")
        assert info["total"] == len(placed)
        for row in info["lessons"]:
            assert row["id"] not in unique
            unique.add(row["id"])
            visible += int(row.get("replacementStatus") == "computer-room-fallback")
    assert len(unique) == len(placed) and visible == expected
    return dict(published=len(unique), reserveMarked=visible, draftSeconds=draft_time,
                previewSeconds=preview_time, confirmSeconds=elapsed, revision=published["revision"])


pc_entry = next((row for row in call("catalog/snapshot")["equipment"] if row["name"] == "Компьютеры"), None)
PC_ID = pc_entry["id"] if pc_entry else call("catalog/equipment", {"name": "Компьютеры"}, 201)["id"]

if args.oversubscribed_large:
    run("overloaded-10k", 10000, 100, 60, 1, 5, 2, 0, 12, partial_check=True)
    raise SystemExit(0)

if args.archive_overlay:
    run("archive-overlay-10k", 10000, 100, 60, 35, 6, 7, 0, 12, fallback=True, publish=True)
    stats = call("public/search?kind=groups&page=1")
    assert stats["total"] == 348628
    print(json.dumps(dict(case="archive-overlay", allPublicRows=stats["total"])), flush=True)
    raise SystemExit(0)

if args.bulk_reserve_publication:
    run("bulk-reserve-201", 402, 3, 3, 5, 6, 7, 0, 4, fallback=True, publish=True)
    run("bulk-reserve-5000", 10000, 100, 60, 35, 6, 7, 0, 12, fallback=True, publish=True)
    raise SystemExit(0)


def targeted():
    first = "2026-09-07"
    def entity(kind, name, **kw):
        return call("catalog/" + kind, {"name": "quality-targeted-" + name, **kw}, 201)["id"]
    def planning(endpoint, **kw):
        return call("planning/" + endpoint, {"version": 0, "input": kw})["id"]
    sid = entity("subjects", "subject")
    gid = entity("groups", "group", studentCount=30)
    tid = entity("teachers", "teacher", subjectIds=[sid])
    common = entity("equipment", "exclusive")
    projectors = entity("equipment", "projector")
    def room(name, cap, equipment):
        return entity("rooms", name, capacity=cap, equipmentKnown=True, equipmentIds=equipment)

    room("pc-too-small", 29, [common, PC_ID])
    ordinary = room("room", 30, [common])
    first_cal = planning("calendars", name="quality-fallback", **{"from": first}, to=first, excludedDates=[],
                         slots=[{"weekday": 1, "startsAt": "10:00", "endsAt": "11:30"}])
    source = dict(kind="Лабораторная", subjectId=sid, teacherIds=[tid], participants=[dict(groupId=gid, subgroup=0)],
                  **{"from": first}, to=first, lessonCount=1, durationMinutes=90)
    fallback_id = planning("workload", **source, equipmentIds=[common, PC_ID])
    protected = planning("workload", **source, equipmentIds=[common, PC_ID, projectors])
    def preview(cal, ids, fallback, balance=False):
        return call("planning/workload-calculation/preview", dict(calendarId=cal, workloadIds=ids,
                    allowComputerRoomFallback=fallback, balanceStudentDay=balance))
    assert not preview(first_cal, [fallback_id], False)["placed"]
    assert not preview(first_cal, [protected], True)["placed"]
    flow = preview(first_cal, [fallback_id], True)
    row = flow["placed"][0]
    assert not flow["unplaced"] and row["roomId"] == ordinary and row["computerRoomFallback"]
    draft = call(f"planning/workload-calculation/{flow['calculationId']}/apply", {})["id"]
    plan = call(f"planning/generated-drafts/{draft}/publication-preview", {})
    assert len(plan["exceptions"]) == 1 and "компьютеров" in plan["exceptions"][0]["reasons"][0].lower()
    confirm = f"planning/generated-drafts/{draft}/publication-plans/{plan['id']}/confirm"
    assert call(confirm, {}, 409)
    assert call(confirm+"-exceptions", {"lessons":[{"workloadId":protected,"number":1}]}, 400)
    # A new legitimate room block after generating the plan cannot be waived
    # by the equipment exception. It has to be removed before test publication.
    block_id = planning("unavailability", kind="rooms", resourceId=ordinary, date=first,
                        startsAt="10:00", endsAt="11:30", reason="Later test block")
    key = dict(lessons=[dict(workloadId=fallback_id, number=row["number"])])
    assert call(confirm+"-exceptions", key, 409)
    req = urllib.request.Request(args.origin+"/api/planning/unavailability/"+str(block_id)+"?version=1", headers={"Authorization":"Bearer "+token}, method="DELETE")
    with client.open(req,timeout=10) as r: assert r.status == 204
    assert call(confirm+"-exceptions", key)["revision"] == 1
    published = call("public/search?kind=groups&page=1")
    assert published["total"] == 1
    assert published["lessons"][0]["replacementStatus"] == "computer-room-fallback"
    # Different starts can still overlap: the room prefilter must not replace the full check.
    shifted_group = entity("groups", "shifted-group", studentCount=30)
    shifted_teacher = entity("teachers", "shifted-teacher", subjectIds=[sid])
    shifted_calendar = planning("calendars", name="quality-overlapping-starts", **{"from":first}, to=first,
        excludedDates=[], slots=[dict(weekday=1,startsAt="09:00",endsAt="10:30"),
                                dict(weekday=1,startsAt="12:00",endsAt="13:30")])
    shifted = dict(source, teacherIds=[shifted_teacher], participants=[dict(groupId=shifted_group,subgroup=0)])
    shifted_load = planning("workload", **shifted, equipmentIds=[common,PC_ID])
    shifted_result = preview(shifted_calendar,[shifted_load],True)
    assert len(shifted_result["placed"]) == 1 and shifted_result["placed"][0]["startsAt"][:5] == "12:00"
    assert shifted_result["placed"][0]["roomId"] == ordinary and shifted_result["placed"][0]["computerRoomFallback"]
    actual_pc = room("pc-thirty", 30, [common, PC_ID])
    pc_day = "2026-09-08"
    late_pc_cal = planning("calendars", name="quality-prefer-pc", **{"from": pc_day}, to="2026-09-09", excludedDates=[],
                         slots=[{"weekday": d, "startsAt": "10:00", "endsAt": "11:30"} for d in (2,3)])
    planning("unavailability", kind="rooms", resourceId=actual_pc, date=pc_day,
             startsAt="10:00",endsAt="11:30",reason="Computer room closed on Tuesday")
    extra = dict(source, **{"from":pc_day,"to":"2026-09-09"})
    pc_load = planning("workload", **extra, equipmentIds=[common,PC_ID])
    pc_result = preview(late_pc_cal,[pc_load],True)
    assert len(pc_result["placed"]) == 1
    assert pc_result["placed"][0]["date"] == "2026-09-09" and pc_result["placed"][0]["roomId"] == actual_pc
    assert not pc_result["placed"][0].get("computerRoomFallback")
    group_pair = entity("groups", "paired-group", studentCount=30)
    teacher_pair = entity("teachers", "paired-teacher", subjectIds=[sid])
    cal = planning("calendars", name="quality-paired", **{"from": first}, to="2026-09-12", excludedDates=[],
                   slots=[dict(weekday=day,startsAt=start,endsAt=end) for day, choices in
                          [(1,[("17:45","19:15"),("19:30","21:00")]),(6,[("10:00","11:30"),("11:45","13:15")])] for start,end in choices])
    separate = dict(source, teacherIds=[teacher_pair], participants=[dict(groupId=group_pair,subgroup=0)], to="2026-09-12")
    pair_ids = [planning("workload", **separate, equipmentIds=[common]) for _ in range(2)]
    default = preview(cal,pair_ids,False)
    assert len(default["placed"]) == 2 and all(r["date"]==first for r in default["placed"])
    improved = preview(cal,pair_ids,False,True)
    assert len(improved["placed"]) == 2 and all(r["date"]=="2026-09-12" for r in improved["placed"])
    q = improved["qualityReport"]
    assert q["pairedMoves"] == 1 and q["before"]["penalty"] == 10 and q["after"]["penalty"] == 8
    print(json.dumps(dict(case="targeted", exception="manual approval and renewed conflict validation", paired="10→8")),flush=True)

def exact_room_grid():
    """Compare same-slot placements to exhaustive assignment, including hard room restrictions."""
    rng = random.Random(4809)
    first = "2026-09-07"
    scenarios = [
        ("counterexample", [0, 1], [(1, 30, False), (0, 30, False)]),
        ("reverse-loads", [1, 0], [(1, 30, False), (0, 30, False)]),
        ("reverse-rooms", [0, 1], [(0, 30, False), (1, 30, False)]),
        ("too-small", [0, 1], [(1, 30, False), (0, 29, False)]),
        ("unavailable", [0, 1], [(1, 30, False), (0, 30, True)]),
        ("no-projector", [0, 1], [(0, 30, False), (0, 30, False)]),
        ("two-moves", [1, 2, 4], [(5, 30, False), (3, 30, False), (2, 30, False)]),
    ]
    for i in range(32):
        scenarios.append((str(i), [rng.randrange(8) for _ in range(rng.randrange(2, 6))],
            [(rng.randrange(8), rng.choice((29, 30, 30)), rng.random() < .15) for _ in range(rng.randrange(2, 6))]))
    counterexample = None
    for name, requirements, rooms in scenarios:
        def entity(kind, suffix, **fields):
            return call("catalog/" + kind, {"name":f"room-grid-{name}-{suffix}", **fields}, 201)["id"]

        def planning(endpoint, **fields):
            return call("planning/" + endpoint, {"version":0,"input":fields})["id"]

        keys = [entity("equipment", f"key-{i}") for i in range(3)]
        common = entity("equipment", "common")
        subject = entity("subjects", "subject")
        cal = planning("calendars", name=f"room-grid-{name}", **{"from":first}, to=first, excludedDates=[],
                       slots=[dict(weekday=1,startsAt="10:00",endsAt="11:30")])
        def gear(mask): return [key for bit,key in enumerate(keys) if mask & (1 << bit)]

        room_ids, work_ids = [], []
        for i,(mask, cap, blocked) in enumerate(rooms):
            rid = entity("rooms", f"room-{i}", capacity=cap, equipmentKnown=True, equipmentIds=[common,*gear(mask)])
            room_ids.append(rid)
            if blocked:
                planning("unavailability", kind="rooms",resourceId=rid,date=first,
                         startsAt="10:00",endsAt="11:30",reason="Test closure")
        for i,mask in enumerate(requirements):
            gid = entity("groups", f"group-{i}",studentCount=30)
            tid = entity("teachers", f"teacher-{i}",subjectIds=[subject])
            work_ids.append(planning("workload", kind="Лабораторная",subjectId=subject,teacherIds=[tid],
                participants=[dict(groupId=gid,subgroup=0)], **{"from":first},to=first,
                lessonCount=1,durationMinutes=90,equipmentIds=[common,PC_ID,*gear(mask)]))
        eligible = [{i for i,(has,cap,blocked) in enumerate(rooms)
                     if (need & has) == need and cap >= 30 and not blocked} for need in requirements]
        def optimal(i, used):
            if i == len(eligible): return 0
            return max([optimal(i+1,used)] + [1+optimal(i+1,used|{j}) for j in eligible[i]-used])
        expect = optimal(0, set())
        base = dict(calendarId=cal,workloadIds=work_ids)
        if name == "counterexample":
            assert not call("planning/workload-calculation/preview",base)["placed"]
        result = call("planning/workload-calculation/preview",dict(base,allowComputerRoomFallback=True))
        assert not result.get("fallbackReport", {}).get("limitReached"), name
        placed = result["placed"]
        print(json.dumps(dict(case=name,placed=len(placed),optimum=expect)),flush=True)
        assert len(placed) == expect == len({row["roomId"] for row in placed}), (name, len(placed), expect)
        assert sum(item["count"] for item in result["unplaced"]) + expect == len(work_ids), name
        if name == "counterexample":
            counterexample = result
        for row in placed:
            i,j = work_ids.index(row["workloadId"]),room_ids.index(row["roomId"])
            assert j in eligible[i] and row.get("computerRoomFallback"), (name, i, j)
    assert counterexample
    draft = call(f"planning/workload-calculation/{counterexample['calculationId']}/apply", {})["id"]
    plan = call(f"planning/generated-drafts/{draft}/publication-preview", {})
    assert len(plan["exceptions"]) == 2, plan
    assert all(len(item["reasons"]) == 1 and "компьютеров" in item["reasons"][0].lower() for item in plan["exceptions"])
    confirm = f"planning/generated-drafts/{draft}/publication-plans/{plan['id']}/confirm"
    assert call(confirm, {}, 409)
    selection = [dict(workloadId=p["workloadId"],number=p["number"]) for p in counterexample["placed"]]
    assert call(confirm+"-exceptions", {"lessons":selection})["revision"] == 1
    visible = call("public/search?kind=groups&page=1")
    assert visible["total"] == 2 and all(r["replacementStatus"] == "computer-room-fallback" for r in visible["lessons"])
    print(json.dumps(dict(case="exact-room-grid", scenarios=len(scenarios), published=visible["total"], warnings=2)),flush=True)

if args.room_oracle_only:
    exact_room_grid()
    raise SystemExit(0)

def exact_grid():
    rng = random.Random(4809)
    first, last = "2026-09-07", "2026-09-12"
    def entity(kind, **fields):
        return call("catalog/" + kind, {"name":"quality-grid-" + kind, **fields}, 201)["id"]
    subject = entity("subjects")
    group = entity("groups", studentCount=30)
    teacher = entity("teachers", subjectIds=[subject])
    equipment = entity("equipment")
    entity("rooms", capacity=30, equipmentKnown=True, equipmentIds=[equipment])
    population = [(day, a, b) for day in (1, 2, 6) for a,b in
                  [("08:30","10:05"),("10:15","11:50"),("12:00","13:35"),("14:15","15:50"),
                   ("16:00","17:35"),("17:45","19:20"),("19:30","21:05")]]
    hit = total_before = total_after = total_best = 0
    worst_gap = 0
    for i in range(36):
        options = sorted(rng.sample(population, rng.randint(8,13)))
        quantity = rng.randint(3, min(len(options), 9))
        # Room has enough capacity and all intervals are non-overlapping. Every
        # subset of this size is feasible, so this is a genuine brute-force minimum.
        def score(selection):
            return student_score([dict(date=(dt.date.fromisoformat(first) + dt.timedelta(days=d-1)).isoformat(),
                startsAt=a, endsAt=b, participants=[dict(groupId=group)]) for d,a,b in selection])["penalty"]
        best = min(map(score, itertools.combinations(options, quantity)))
        cal = call("planning/calendars", {"version":0,"input":{"name":f"quality-grid-{i}", "from":first,"to":last,
                   "excludedDates":[],"slots":[dict(weekday=d,startsAt=a,endsAt=b) for d,a,b in options]}})["id"]
        work = call("planning/workload", {"version":0,"input":{"kind":"Лабораторная","subjectId":subject,
                    "teacherIds":[teacher], "participants":[dict(groupId=group,subgroup=0)],"from":first,"to":last,
                    "lessonCount":quantity, "durationMinutes":95, "equipmentIds":[equipment]}})["id"]
        result = call("planning/workload-calculation/preview",dict(calendarId=cal,workloadIds=[work],balanceStudentDay=True))
        quality = result["qualityReport"]
        assert quantity == len(result["placed"]) == len({(r["date"],r["startsAt"]) for r in result["placed"]})
        before, after = quality["before"]["penalty"], quality["after"]["penalty"]
        assert best <= after <= before and after==student_score(result["placed"])["penalty"]
        hit += int(after==best)
        worst_gap = max(worst_gap, after-best)
        total_before += before; total_after += after; total_best += best
    print(json.dumps(dict(case="exact-grid", scenarios=36, optimumHits=hit, baseline=total_before,
                          balanced=total_after, exact=total_best, worstGap=worst_gap)), flush=True)

cases = [
    ("small", 64, 6, 6, 5, 6, 7, 3),
    ("medium", 240, 6, 6, 5, 6, 7, 3),
    ("groups", 240, 12, 6, 5, 6, 7, 3),
    ("teachers", 240, 6, 2, 5, 6, 7, 3),
    ("rooms", 240, 6, 6, 2, 6, 7, 1),
    ("slots", 240, 6, 6, 5, 5, 5, 3),
    ("equipment", 240, 6, 6, 5, 6, 7, 1),
    ("no-pc", 240, 6, 6, 5, 6, 7, 0, 4, False, True),
    ("blocked", 240, 6, 6, 5, 6, 7, 3, 4, True),
    ("load1k", 1000, 20, 20, 14, 6, 7, 7, 5),
    ("load3k", 3000, 35, 25, 16, 6, 7, 7, 10),
]
if args.include_max: cases.append(("max10k", 10000, 100, 60, 35, 6, 7, 16, 12))
if not args.only_targeted:
    assert any(list(map(lambda case: run(*case), cases))), "No scenario improved."
    assert call("public/version")["revision"] == 0

    if args.extended:
        # Vary scarcity and calendar pressure; each case uses equipment unique to its own rooms.
        for i, (rooms, pc, days, daily) in enumerate([(2, 0, 6, 7), (2, 1, 5, 5), (3, 0, 5, 5), (3, 1, 5, 6),
                (3, 2, 6, 5), (4, 0, 5, 6), (4, 1, 6, 7), (4, 2, 5, 5), (4, 3, 6, 7), (5, 0, 5, 7),
                (5, 1, 5, 6), (5, 2, 6, 7), (5, 4, 4, 6), (8, 1, 4, 5), (8, 0, 6, 7)]):
            run(f"mixed-{i}", 192 + i * 4, 8, 3 + i % 4, rooms, days, daily, pc, 4, i % 3 == 0, True)
if args.large_reserve:
    run("no-pc-3k", 3000, 35, 25, 16, 6, 7, 0, 10, False, True)
    run("no-pc-10k", 10000, 100, 60, 35, 6, 7, 0, 12, False, True)
if args.oracle_grid:
    exact_grid()
targeted()
