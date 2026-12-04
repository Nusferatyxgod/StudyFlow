"""Integration checks against the running local Docker Compose application."""
import http.client
import json
import os
import subprocess
import time
import urllib.error
import urllib.request
BASE = "http://localhost:8080"
def request(method, path, data=None, token=None, expected=200):
    headers = {"Content-Type": "application/json"}
    if token: headers["Authorization"] = "Bearer " + token
    req = urllib.request.Request(BASE + path, data=None if data is None else json.dumps(data).encode(), headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=10) as response: status, body = response.status, response.read()
    except urllib.error.HTTPError as error: status, body = error.code, error.read()
    assert status == expected, (method, path, status, expected, body.decode())
    return json.loads(body) if body else None

def login(name, password): return request("POST", "/api/auth/login", {"login": name, "password": password})["token"]
dispatcher = login("dispatcher", os.environ["DISPATCHER_PASSWORD"])
student = login("student", os.environ["STUDENT_PASSWORD"])
request("POST", "/api/auth/login", {"login": "dispatcher", "password": "wrong"}, expected=401)
request("POST", "/api/auth/login", {"login": "nobody", "password": "wrong"}, expected=401)
request("GET", "/api/auth/session", expected=401)
request("GET", "/api/auth/session", token="A" * 64, expected=401)
assert request("GET", "/api/auth/session", token=dispatcher)["role"] == "dispatcher"
for kind in ["rooms", "groups", "teachers", "subjects", "equipment"]:
    request("GET", "/api/catalog/" + kind, expected=401)
    request("GET", "/api/catalog/" + kind, token=student, expected=403)
    assert request("GET", "/api/catalog/" + kind, token=dispatcher)
    for method in ["POST", "PUT", "DELETE"]:
        suffix = "" if method == "POST" else "/1"
        request(method, "/api/catalog/" + kind + suffix, {"name": "Forbidden"} if method != "DELETE" else None, student, expected=403)
request("POST", "/api/catalog/rooms", {"name": "Bad", "capacity": 0, "roomType": "Лекционная"}, dispatcher, 400)
request("POST", "/api/catalog/groups", {"name": "Bad", "studentCount": -1}, dispatcher, 400)
request("POST", "/api/catalog/subjects", {"name": "Bad", "code": ""}, dispatcher, 400)
request("POST", "/api/catalog/teachers", {"name": "Bad", "subjectIds": [999999]}, dispatcher, 409)
assert not any(x["name"] == "Bad" for x in request("GET", "/api/catalog/teachers", token=dispatcher))
equipment = request("POST", "/api/catalog/equipment", {"name": "CI-проектор"}, dispatcher, 201)
subject = request("POST", "/api/catalog/subjects", {"name": "CI-дисциплина", "code": "CI"}, dispatcher, 201)
room = request("POST", "/api/catalog/rooms", {"name": "CI-аудитория", "capacity": 25, "roomType": "Лаборатория", "equipmentIds": [equipment["id"], equipment["id"]]}, dispatcher, 201)
teacher = request("POST", "/api/catalog/teachers", {"name": "CI-преподаватель", "subjectIds": [1, subject["id"]]}, dispatcher, 201)
group = request("POST", "/api/catalog/groups", {"name": "CI-группа", "studentCount": 25}, dispatcher, 201)
assert room["id"] > 3 and room["equipmentIds"] == [equipment["id"]]
assert len(teacher["subjectIds"]) == 2
request("DELETE", "/api/catalog/equipment/" + str(equipment["id"]), token=dispatcher, expected=409)
request("DELETE", "/api/catalog/subjects/" + str(subject["id"]), token=dispatcher, expected=409)
request("POST", "/api/catalog/groups", {"name": "CI-группа", "studentCount": 10}, dispatcher, 409)
request("PUT", "/api/catalog/rooms/" + str(room["id"]), {"name": "CI-аудитория-2", "capacity": 40, "roomType": "Компьютерная", "equipmentIds": [999999]}, dispatcher, 409)
assert next(x for x in request("GET", "/api/catalog/rooms", token=dispatcher) if x["id"] == room["id"])["name"] == "CI-аудитория"
updated = request("PUT", "/api/catalog/rooms/" + str(room["id"]), {"name": "CI-аудитория-2", "capacity": 40, "roomType": "Компьютерная", "equipmentIds": []}, dispatcher)
assert updated["capacity"] == 40 and updated["equipmentIds"] == []
request("PUT", "/api/catalog/groups/999999", {"name": "Missing", "studentCount": 5}, dispatcher, 404)
request("DELETE", "/api/catalog/groups/999999", token=dispatcher, expected=404)
# The session and catalogue survive service restarts; the migration runs only once.
subprocess.run(["docker", "compose", "restart", "catalog", "identity"], check=True)
for _ in range(60):
    try:
        with urllib.request.urlopen("http://localhost:5104/health/ready", timeout=5): pass
        with urllib.request.urlopen("http://localhost:5101/health/ready", timeout=5): pass
        # Check the routed endpoint as well: proxy DNS can lag behind restarted services.
        probe = urllib.request.Request(BASE + "/api/auth/session", headers={"Authorization": "Bearer " + dispatcher})
        with urllib.request.urlopen(probe, timeout=5) as response:
            assert json.load(response)["role"] == "dispatcher"
        # Готовность Identity не гарантирует обновление DNS другого маршрута nginx.
        catalog_probe = urllib.request.Request(BASE + "/api/catalog/groups", headers={"Authorization": "Bearer " + dispatcher})
        with urllib.request.urlopen(catalog_probe, timeout=5) as response:
            assert any(x["id"] == group["id"] for x in json.load(response))
        break
    except urllib.error.HTTPError as error:
        if error.code not in (404, 502, 503): raise
        time.sleep(1)
    except (urllib.error.URLError, OSError, http.client.HTTPException): time.sleep(1)
else: raise AssertionError("Services did not become ready after restart")
assert request("GET", "/api/auth/session", token=dispatcher)["role"] == "dispatcher"
assert any(x["id"] == group["id"] for x in request("GET", "/api/catalog/groups", token=dispatcher))
for kind, entry in [("rooms", room), ("teachers", teacher), ("groups", group), ("equipment", equipment), ("subjects", subject)]:
    request("DELETE", f"/api/catalog/{kind}/{entry['id']}", token=dispatcher, expected=204)
request("POST", "/api/auth/logout", token=dispatcher, expected=204)
request("GET", "/api/auth/session", token=dispatcher, expected=401)
request("GET", "/api/catalog/rooms", token=dispatcher, expected=401)
request("POST", "/api/auth/logout", token=student, expected=204)
# Tokens expire at the database boundary; a syntactically valid expired token is rejected.
expired = login("student", os.environ["STUDENT_PASSWORD"])
subprocess.run(["docker", "compose", "exec", "-T", "identity-db", "psql", "-U", "studyflow", "-d", "identity", "-c", "UPDATE sessions SET expires_at = now() - interval '1 minute'"], check=True, stdout=subprocess.DEVNULL)
request("GET", "/api/auth/session", token=expired, expected=401)
print("Catalogue CRUD, relations, rollback, persistence, roles, logout and expiry passed")
