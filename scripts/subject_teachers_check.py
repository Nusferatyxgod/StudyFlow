"""Проверки закрепления преподавателей за дисциплинами в тестовом Compose."""
from concurrent.futures import ThreadPoolExecutor
import json
import os
import urllib.error
import urllib.request

BASE = "http://localhost:8080"


def request(method, path, data=None, token=None, expected=200):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    req = urllib.request.Request(BASE + path, method=method, headers=headers,
                                 data=None if data is None else json.dumps(data).encode())
    try:
        with urllib.request.urlopen(req, timeout=15) as response:
            status, body = response.status, response.read()
    except urllib.error.HTTPError as error:
        status, body = error.code, error.read()
    assert status in ([expected] if isinstance(expected, int) else expected), (method, path, status, body.decode())
    return status, json.loads(body) if body else None


_, session = request("POST", "/api/auth/login", {"login": "dispatcher", "password": os.environ["DISPATCHER_PASSWORD"]})
token = session["token"]
_, student = request("POST", "/api/auth/login", {"login": "student", "password": os.environ["STUDENT_PASSWORD"]})
created = {kind: [] for kind in ("subjects", "teachers", "rooms", "groups")}
lesson_id = None


def create(kind, data):
    _, entry = request("POST", "/api/catalog/" + kind, data, token, 201)
    created[kind].append(entry["id"])
    return entry


def read(kind, entry_id):
    _, entries = request("GET", "/api/catalog/" + kind, token=token)
    return next(entry for entry in entries if entry["id"] == entry_id)


try:
    a = create("teachers", {"name": "CI закрепление А"})
    b = create("teachers", {"name": "CI закрепление Б"})
    subject = create("subjects", {"name": "CI основной предмет", "code": "CI-SUBJECT", "teacherIds": [a["id"], a["id"]]})
    other = create("subjects", {"name": "CI второй предмет", "teacherIds": [a["id"]]})
    assert subject["teacherIds"] == [a["id"]]
    assert read("teachers", a["id"])["subjectIds"] == sorted([subject["id"], other["id"]])
    path = f"/api/catalog/subjects/{subject['id']}"
    request("PUT", path, {"name": "Недоступно", "teacherIds": []}, expected=401)
    request("PUT", path, {"name": "Недоступно", "teacherIds": [], "expectedTeacherIds": [a["id"]]}, student["token"], 403)
    request("PUT", path, {"name": subject["name"], "teacherIds": []}, token, 400)
    request("POST", "/api/catalog/groups", {"name": "Неверный тип", "teacherIds": [a["id"]]}, token, 400)
    request("POST", "/api/catalog/subjects", {"name": "Неверный ID", "teacherIds": [0]}, token, 400)
    request("POST", "/api/catalog/subjects", {"name": "Неверный преподаватель", "teacherIds": [999999]}, token, 409)
    _, subjects = request("GET", "/api/catalog/subjects", token=token)
    assert not any(entry["name"] == "Неверный преподаватель" for entry in subjects)

    # Переименование через старый API не снимает закрепления.
    request("PUT", f"/api/catalog/teachers/{a['id']}", {"name": "CI закрепление А новое"}, token)
    request("PUT", path, {"name": subject["name"], "code": subject["code"]}, token)
    assert read("subjects", subject["id"])["teacherIds"] == [a["id"]]
    assert read("teachers", a["id"])["subjectIds"] == sorted([subject["id"], other["id"]])

    # При неверной связи откатываются и название, и список преподавателей.
    request("PUT", path, {"name": "Не должно сохраниться", "teacherIds": [999999], "expectedTeacherIds": [a["id"]]}, token, 409)
    assert read("subjects", subject["id"])["name"] == subject["name"]
    assert read("subjects", subject["id"])["teacherIds"] == [a["id"]]

    group = create("groups", {"name": "CI группа закрепления", "studentCount": 10})
    room = create("rooms", {"name": "CI аудитория закрепления", "capacity": 20, "roomType": "Лекционная"})
    # Старый клиент может отправить обратно весь ответ, включая teacherIds: [].
    _, echoed_room = request("PUT", f"/api/catalog/rooms/{room['id']}", dict(room, capacity=25), token)
    assert echoed_room["capacity"] == 25
    lesson = {"groupId": group["id"], "teacherId": a["id"], "subjectId": subject["id"], "roomId": room["id"],
              "date": "2026-11-02", "startsAt": "09:00", "endsAt": "10:30", "equipmentIds": []}
    request("POST", "/api/planning/lessons", dict(lesson, teacherId=b["id"]), token, 409)
    _, saved_lesson = request("POST", "/api/planning/lessons", lesson, token)
    lesson_id = saved_lesson["id"]
    request("DELETE", f"/api/planning/lessons/{lesson_id}", token=token, expected=204)
    lesson_id = None

    # Две записи из одного исходного состояния: проходит только одна.
    def replace(ids):
        return request("PUT", path, {"name": subject["name"], "code": subject["code"], "teacherIds": ids,
                                     "expectedTeacherIds": [a["id"]]}, token, [200, 409])[0]
    with ThreadPoolExecutor(max_workers=2) as pool:
        assert sorted(pool.map(replace, ([b["id"]], []))) == [200, 409]
    assert read("subjects", other["id"])["teacherIds"] == [a["id"]]
    current = read("subjects", subject["id"])
    request("PUT", path, {"name": subject["name"], "teacherIds": [b["id"]], "expectedTeacherIds": current["teacherIds"]}, token)
    request("PUT", path, {"name": "Устаревшее изменение", "teacherIds": [], "expectedTeacherIds": [a["id"]]}, token, 409)
    assert read("subjects", subject["id"])["name"] == subject["name"]
    assert read("teachers", a["id"])["subjectIds"] == [other["id"]]
    assert read("teachers", b["id"])["subjectIds"] == [subject["id"]]

    # Удаление преподавателя снимает только его связи; обе дисциплины остаются.
    request("DELETE", f"/api/catalog/teachers/{b['id']}", token=token, expected=204)
    created["teachers"].remove(b["id"])
    assert read("subjects", subject["id"])["teacherIds"] == []
    assert read("subjects", other["id"])["teacherIds"] == [a["id"]]
    _, snapshot = request("GET", "/api/catalog/snapshot", token=token)
    assert next(entry for entry in snapshot["subjects"] if entry["id"] == subject["id"])["teacherIds"] == []
    print("Закрепления: создание, замена, сохранность дисциплин, права, откат, конкурентные изменения и проверки Planning прошли")
finally:
    if lesson_id is not None:
        request("DELETE", f"/api/planning/lessons/{lesson_id}", token=token, expected=204)
    for kind in ("teachers", "subjects", "rooms", "groups"):
        for entry_id in created[kind]:
            request("DELETE", f"/api/catalog/{kind}/{entry_id}", token=token, expected=204)
    for session_token in (token, student["token"]):
        request("POST", "/api/auth/logout", token=session_token, expected=204)

