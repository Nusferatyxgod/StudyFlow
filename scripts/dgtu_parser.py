from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import threading
import time
import zipfile
from collections import defaultdict
from concurrent.futures import ThreadPoolExecutor, as_completed
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path
from typing import Any
from zoneinfo import ZoneInfo

import requests
from bs4 import BeautifulSoup

BASE_SITE = "https://edu.donstu.ru"
BASE_API = f"{BASE_SITE}/api/"
ACADEMIC_YEAR = "2026-2027"
SCHEMA_VERSION = "0.1"
TIMEZONE = "Europe/Moscow"
TARGET_FACULTIES = {
    34: "ИиВТ",
    31: "АМиУ",
    95: "ИКИ",
}
USER_AGENT = "StudyFlow-DGTU-collector/0.1 (+public timetable data; no authentication)"

_thread_local = threading.local()


def session() -> requests.Session:
    s = getattr(_thread_local, "session", None)
    if s is None:
        s = requests.Session()
        s.headers.update({"User-Agent": USER_AGENT, "Accept": "application/json,text/html;q=0.9,*/*;q=0.8"})
        _thread_local.session = s
    return s


def now_moscow() -> str:
    return datetime.now(ZoneInfo(TIMEZONE)).replace(microsecond=0).isoformat()


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def stable_hash(value: str) -> str:
    return hashlib.sha256(value.encode("utf-8")).hexdigest()[:24]


def json_dump_bytes(obj: Any) -> bytes:
    return (json.dumps(obj, ensure_ascii=False, indent=2, sort_keys=False) + "\n").encode("utf-8")


def write_json(path: Path, obj: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(json_dump_bytes(obj))


def envelope(dataset_id: str, entity_type: str, items: list[dict[str, Any]]) -> dict[str, Any]:
    return {
        "schemaVersion": SCHEMA_VERSION,
        "datasetId": dataset_id,
        "entityType": entity_type,
        "items": items,
    }


def normalize_year(value: Any) -> str:
    if value is None:
        return ""
    s = str(value).strip().replace("/", "-").replace("–", "-").replace("—", "-")
    s = re.sub(r"\s+", "", s)
    return s


def normalize_date(value: Any) -> str | None:
    if value in (None, ""):
        return None
    s = str(value).strip()
    m = re.match(r"^(\d{4}-\d{2}-\d{2})", s)
    if m:
        try:
            return datetime.strptime(m.group(1), "%Y-%m-%d").strftime("%Y-%m-%d")
        except ValueError:
            return None
    for fmt in ("%d.%m.%Y", "%d/%m/%Y"):
        try:
            return datetime.strptime(s, fmt).strftime("%Y-%m-%d")
        except ValueError:
            pass
    return None


def normalize_time(value: Any) -> str | None:
    if value in (None, ""):
        return None
    s = str(value).strip()
    m = re.match(r"^(\d{1,2}):(\d{2})", s)
    if not m:
        return None
    hh, mm = int(m.group(1)), int(m.group(2))
    if 0 <= hh <= 23 and 0 <= mm <= 59:
        return f"{hh:02d}:{mm:02d}"
    return None


def positive_int(value: Any) -> int | None:
    try:
        n = int(value)
        return n if n > 0 else None
    except (TypeError, ValueError):
        return None


def parse_lesson_label(label: str) -> tuple[str, dict[str, Any], list[str]]:
    """Выделяет только явные обозначения; исходная подпись хранится отдельно."""
    subgroup_pattern = r"(?:п\s*/\s*г|подгрупп(?:а|ы)?)[\s.:№]*([1-9]\d*(?:\s*[,/и-]\s*[1-9]\d*)*)"
    matches = re.findall(subgroup_pattern, label, flags=re.I)
    numbers = sorted({str(int(n)) for match in matches for n in re.findall(r"\d+", match)}, key=int)
    kinds = [(r"лек(?:ция)?", "lecture"), (r"лаб(?:ораторная)?", "laboratory"),
             (r"пр(?:актика|актическое)?", "practice"), (r"конс(?:ультация)?", "consultation"),
             (r"экз(?:амен)?", "exam"), (r"зчО", "graded_credit"), (r"зч|зач(?:[её]т)?", "credit")]
    kind = {"sourceId": None, "label": None, "code": None}
    subject = label
    for pattern, code in kinds:
        found = re.match(rf"^\s*({pattern})(?:\.(?=\s|$)|(?=\s|$))\s*", subject, re.I)
        if not found:
            found = re.search(rf"\(\s*({pattern})\.?\s*\)", subject, re.I)
        if found:
            kind = {"sourceId": None, "label": found.group(0).strip(), "code": code}
            subject = (subject[:found.start()] + subject[found.end():]).strip()
            break
    subject = re.sub(subgroup_pattern, "", subject, flags=re.I).strip(" ,;()")
    return subject or label, kind, numbers


def source_ref(source_id: str, pointer: str) -> dict[str, str]:
    return {"sourceId": source_id, "pointer": pointer}


def add_ref(refs: list[dict[str, str]], ref: dict[str, str]) -> None:
    key = (ref["sourceId"], ref["pointer"])
    if not any((x["sourceId"], x["pointer"]) == key for x in refs):
        refs.append(ref)


@dataclass
class FetchResult:
    url: str
    status: int | None
    captured_at: str
    body: bytes | None
    json_data: Any | None
    error: str | None
    previous_responses: list[FetchResult] = field(default_factory=list)


def fetch(url: str, *, retries: int = 4, timeout: int = 60) -> FetchResult:
    last_error: str | None = None
    last_response: FetchResult | None = None
    received: list[FetchResult] = []
    for attempt in range(1, retries + 1):
        captured = now_moscow()
        try:
            r = session().get(url, timeout=timeout)
            body = r.content
            parsed = None
            try:
                parsed = r.json()
            except ValueError:
                pass
            if r.status_code == 200:
                return FetchResult(url, r.status_code, captured, body, parsed, None, received)
            last_error = f"HTTP {r.status_code}"
            last_response = FetchResult(url, r.status_code, captured, body, parsed, last_error)
            last_response.previous_responses = received.copy()
            received.append(FetchResult(url, r.status_code, captured, body, parsed, last_error))
            if r.status_code not in (429, 500, 502, 503, 504):
                return last_response
        except requests.RequestException as e:
            last_error = f"{type(e).__name__}: {e}"
        if attempt < retries:
            time.sleep(min(2 ** (attempt - 1), 8))
    return last_response or FetchResult(url, None, now_moscow(), None, None, last_error or "unknown error")


class Collector:
    def __init__(self, out_dir: Path, workers: int, limit_groups: int | None):
        self.out_dir = out_dir
        self.raw_dir = out_dir / "raw"
        self.workers = max(1, min(workers, 8))
        self.limit_groups = limit_groups
        # Дополнительный фильтр используется офлайн-конвертером для небольших частей снимка.
        self.group_ids: set[int] | None = None
        self.started_at = now_moscow()
        stamp = datetime.now(ZoneInfo(TIMEZONE)).strftime("%Y%m%dT%H%M%S%z")
        self.dataset_id = f"dgtu-2026-2027-{stamp}"
        self.sources: list[dict[str, Any]] = []
        self.source_ids: set[str] = set()
        self.raw_json_by_path: dict[str, Any] = {}
        self.issues: list[dict[str, Any]] = []
        self.empty_group_ids: list[str] = []
        self.schedule_status: dict[int, str] = {}

    def issue(self, severity: str, code: str, message: str, *, entity_type: str | None = None,
              entity_id: str | None = None, field: str | None = None,
              source_refs: list[dict[str, str]] | None = None) -> None:
        self.issues.append({
            "severity": severity,
            "code": code,
            "entityType": entity_type,
            "entityId": entity_id,
            "field": field,
            "message": message,
            "sourceRefs": source_refs or [],
        })

    def save_raw(self, result: FetchResult, rel_path: str, source_id: str,
                 context: dict[str, Any]) -> None:
        for index, previous in enumerate(result.previous_responses, 1):
            original_path = Path(rel_path)
            attempt_path = original_path.with_name(f"{original_path.stem}.attempt-{index}{original_path.suffix}").as_posix()
            self.save_raw(previous, attempt_path, f"{source_id}:attempt:{index}", context)
        if source_id in self.source_ids:
            raise RuntimeError(f"Duplicate source id: {source_id}")
        self.source_ids.add(source_id)
        body = result.body if result.body is not None else b""
        path = self.out_dir / rel_path
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(body)
        if result.json_data is not None:
            self.raw_json_by_path[rel_path] = result.json_data
        self.sources.append({
            "id": source_id,
            "url": result.url,
            "method": "GET",
            "capturedAt": result.captured_at,
            "httpStatus": result.status,
            "rawFile": rel_path.replace("\\", "/"),
            "sha256": sha256_bytes(body),
            "context": context,
        })

    def collect_base_sources(self) -> tuple[dict[str, Any] | None, dict[str, Any] | None, dict[str, Any] | None, str | None]:
        calls = [
            ("groups", f"{BASE_API}raspGrouplist", "raw/raspGrouplist.json", "source:dgtu:rasp-groups"),
            ("teachers", f"{BASE_API}raspTeacherlist", "raw/raspTeacherlist.json", "source:dgtu:rasp-teachers"),
            ("audiences", f"{BASE_API}raspAudlist", "raw/raspAudlist.json", "source:dgtu:rasp-audiences"),
            ("faculties_html", f"{BASE_SITE}/Dek/Default.aspx", "raw/faculties.html", "source:dgtu:faculties-page"),
        ]
        results: dict[str, FetchResult] = {}
        for key, url, rel, sid in calls:
            r = fetch(url)
            results[key] = r
            self.save_raw(r, rel, sid, {"facultyId": None, "groupId": None})
            if r.status != 200:
                self.issue("error", "SOURCE_FETCH_FAILED", f"Не удалось получить {url}: {r.error}",
                           source_refs=[source_ref(sid, "")])
            elif key != "faculties_html" and (not isinstance(r.json_data, dict) or not isinstance(r.json_data.get("data"), list)):
                self.issue("error", "INVALID_CATALOG_SHAPE", f"Источник {key} не содержит ожидаемый data[].", source_refs=[source_ref(sid, "")])
        return (
            results["groups"].json_data if results["groups"].status == 200 else None,
            results["teachers"].json_data if results["teachers"].status == 200 else None,
            results["audiences"].json_data if results["audiences"].status == 200 else None,
            results["faculties_html"].body.decode("utf-8", errors="replace") if results["faculties_html"].status == 200 and results["faculties_html"].body else None,
        )

    def parse_faculty_names(self, html: str | None) -> dict[int, str | None]:
        names = {fid: None for fid in TARGET_FACULTIES}
        if not html:
            return names
        soup = BeautifulSoup(html, "html.parser")
        for a in soup.find_all("a", href=True):
            href = a.get("href", "")
            for fid in TARGET_FACULTIES:
                if re.search(rf"(?:^|[?&])id={fid}(?:&|$)", href) and "f=facultet" in href:
                    text = a.get_text(" ", strip=True)
                    if text:
                        names[fid] = text
        return names

    def normalize(self, groups_root: dict[str, Any] | None, teachers_root: dict[str, Any] | None,
                  audiences_root: dict[str, Any] | None, faculties_html: str | None) -> dict[str, Any]:
        if not isinstance(groups_root, dict) or not isinstance(groups_root.get("data"), list):
            raise RuntimeError("raspGrouplist не вернул ожидаемый JSON data[]; нормализация остановлена, raw сохранён.")

        group_rows = groups_root["data"]
        filtered: list[tuple[int, dict[str, Any]]] = []
        for idx, row in enumerate(group_rows):
            if self.group_ids is not None and row.get("id") not in self.group_ids:
                continue
            try:
                fid = int(row.get("facultyID")) if row.get("facultyID") is not None else None
            except (TypeError, ValueError):
                fid = None
            if fid not in TARGET_FACULTIES:
                continue
            year_name = normalize_year(row.get("yearName"))
            if year_name and year_name != ACADEMIC_YEAR:
                continue
            filtered.append((idx, row))

        if self.limit_groups is not None:
            filtered = filtered[: self.limit_groups]
            self.issue("info", "LIMITED_TEST_RUN", f"Сбор ограничен первыми {self.limit_groups} группами параметром --limit-groups.")

        faculty_names = self.parse_faculty_names(faculties_html)
        faculties: list[dict[str, Any]] = []
        for fid, short in TARGET_FACULTIES.items():
            if fid is None:
                continue  # Отсутствующий факультет остаётся null, без выдуманного ID.
            group_index = next((idx for idx, row in filtered if str(row.get('facultyID')) == str(fid)), None)
            faculties.append({
                "id": f"faculty:dgtu:{fid}",
                "sourceId": str(fid),
                "name": faculty_names.get(fid),
                "shortName": short,
                "sourceRefs": [source_ref("source:dgtu:faculties-page", "")] + ([source_ref("source:dgtu:rasp-groups", f"/data/{group_index}")] if group_index is not None else []),
            })
            if not faculty_names.get(fid):
                self.issue("warning", "FACULTY_NAME_NOT_PARSED", f"Полное название факультета {short} не извлечено из HTML; name=null.",
                           entity_type="faculties", entity_id=f"faculty:dgtu:{fid}", field="name",
                           source_refs=[source_ref("source:dgtu:faculties-page", "")])

        group_items: dict[int, dict[str, Any]] = {}
        group_raw_index: dict[int, int] = {}
        group_faculty: dict[int, int | None] = {}
        for raw_idx, row in filtered:
            gid = row.get("id")
            name = str(row.get("name") or "").strip()
            if gid is None or not name:
                self.issue("error", "INVALID_GROUP", f"Пропущена группа без id/name в raspGrouplist[{raw_idx}].",
                           source_refs=[source_ref("source:dgtu:rasp-groups", f"/data/{raw_idx}")])
                continue
            gid = int(gid)
            fid = int(row["facultyID"]) if row.get("facultyID") is not None else None
            item = {
                "id": f"group:dgtu:{gid}",
                "sourceId": str(gid),
                "name": name,
                "facultyId": f"faculty:dgtu:{fid}" if fid is not None else None,
                "academicYear": ACADEMIC_YEAR,
                "course": positive_int(row.get("kurs")),
                "studentCount": None,
                "subgroups": [],
                "sourceRefs": [source_ref("source:dgtu:rasp-groups", f"/data/{raw_idx}")],
            }
            group_items[gid] = item
            group_raw_index[gid] = raw_idx
            group_faculty[gid] = fid
        print(f"Найдено групп: {len(group_items)}. Получение расписания...", flush=True)

        # Reference lists from official API.
        teacher_catalog: dict[int, dict[str, Any]] = {}
        teacher_catalog_index: dict[int, int] = {}
        teacher_name_to_ids: dict[str, list[int]] = defaultdict(list)
        if isinstance(teachers_root, dict) and isinstance(teachers_root.get("data"), list):
            for i, row in enumerate(teachers_root["data"]):
                try:
                    tid = int(row.get("id"))
                except (TypeError, ValueError):
                    continue
                teacher_catalog[tid] = row
                teacher_catalog_index[tid] = i
                nm = str(row.get("name") or "").strip()
                if nm:
                    teacher_name_to_ids[nm].append(tid)

        audience_catalog: dict[int, dict[str, Any]] = {}
        audience_catalog_index: dict[int, int] = {}
        audience_name_to_ids: dict[str, list[int]] = defaultdict(list)
        if isinstance(audiences_root, dict) and isinstance(audiences_root.get("data"), list):
            for i, row in enumerate(audiences_root["data"]):
                try:
                    rid = int(row.get("id"))
                except (TypeError, ValueError):
                    continue
                audience_catalog[rid] = row
                audience_catalog_index[rid] = i
                nm = str(row.get("name") or "").strip()
                if nm:
                    audience_name_to_ids[nm].append(rid)

        # Collect schedules with conservative parallelism.
        schedule_results: dict[int, FetchResult] = {}
        with ThreadPoolExecutor(max_workers=self.workers) as pool:
            futures = {pool.submit(fetch, f"{BASE_API}Rasp?idGroup={gid}"): gid for gid in group_items}
            for fut in as_completed(futures):
                gid = futures[fut]
                try:
                    schedule_results[gid] = fut.result()
                except Exception as e:  # safety net; fetch normally absorbs request errors
                    schedule_results[gid] = FetchResult(f"{BASE_API}Rasp?idGroup={gid}", None, now_moscow(), None, None, str(e))
                if len(schedule_results) % 25 == 0 or len(schedule_results) == len(group_items):
                    print(f"Получено ответов: {len(schedule_results)}/{len(group_items)}", flush=True)

        for gid in sorted(group_items):
            r = schedule_results[gid]
            sid = f"source:dgtu:rasp-group:{gid}"
            rel = f"raw/schedules/group-{gid}.json"
            self.save_raw(r, rel, sid, {
                "facultyId": f"faculty:dgtu:{group_faculty[gid]}" if group_faculty[gid] is not None else None,
                "groupId": f"group:dgtu:{gid}",
            })
            if r.status != 200 or not isinstance(r.json_data, dict):
                self.schedule_status[gid] = "failed"
                self.issue("error", "GROUP_SCHEDULE_FETCH_FAILED", f"Не удалось получить расписание группы {group_items[gid]['name']} ({gid}): {r.error}",
                           entity_type="groups", entity_id=f"group:dgtu:{gid}", source_refs=[source_ref(sid, "")])
            else:
                rasp = (r.json_data.get("data") or {}).get("rasp")
                if isinstance(rasp, list):
                    self.schedule_status[gid] = "empty" if len(rasp) == 0 else "ok"
                else:
                    self.schedule_status[gid] = "failed"
                    self.issue("error", "INVALID_SCHEDULE_SHAPE", f"У группы {group_items[gid]['name']} отсутствует data.rasp[].",
                               entity_type="groups", entity_id=f"group:dgtu:{gid}", source_refs=[source_ref(sid, "")])

        teachers: dict[str, dict[str, Any]] = {}
        subjects: dict[str, dict[str, Any]] = {}
        rooms: dict[str, dict[str, Any]] = {}
        lessons: list[dict[str, Any]] = []
        week_types: dict[str, dict[str, Any]] = {}
        subgroup_numbers: dict[int, dict[str, str]] = defaultdict(dict)
        lesson_ids: set[str] = set()
        dates: list[str] = []

        def get_teacher(row: dict[str, Any], gid: int, ref: dict[str, str]) -> str | None:
            raw_id = row.get("кодПреподавателя")
            display = str(row.get("фиоПреподавателя") or row.get("преподаватель") or "").strip()
            tid: int | None = None
            try:
                if raw_id is not None:
                    tid = int(raw_id)
            except (TypeError, ValueError):
                tid = None
            if tid is not None:
                key = f"teacher:dgtu:{tid}"
                cat = teacher_catalog.get(tid)
                if key not in teachers:
                    refs = [ref]
                    department = None
                    if cat is not None:
                        i = teacher_catalog_index[tid]
                        add_ref(refs, source_ref("source:dgtu:rasp-teachers", f"/data/{i}"))
                        department = str(cat.get("kaf") or "").strip() or None
                        display = display or (str(cat.get("name") or "").strip())
                    teachers[key] = {
                        "id": key,
                        "sourceId": str(tid),
                        "displayName": display or f"ID {tid}",
                        "departmentName": department,
                        "sourceRefs": refs,
                    }
                else:
                    add_ref(teachers[key]["sourceRefs"], ref)
                return key
            if not display:
                return None
            # No source ID: do not merge globally by surname/initials; faculty context only.
            fid = group_faculty[gid]
            h = stable_hash(f"teacher|group:{gid}|{display}")
            key = f"teacher:dgtu:hash:{h}"
            if key not in teachers:
                teachers[key] = {
                    "id": key,
                    "sourceId": None,
                    "displayName": display,
                    "departmentName": None,
                    "sourceRefs": [ref],
                }
                self.issue("warning", "TEACHER_ID_UNKNOWN", "Преподаватель без ID сохранён в контексте группы; автоматическое объединение по инициалам не выполнено.",
                           entity_type="teachers", entity_id=key, field="sourceId", source_refs=[ref])
            else:
                add_ref(teachers[key]["sourceRefs"], ref)
            return key

        def get_subject(label: str, gid: int, ref: dict[str, str]) -> str | None:
            if not label:
                return None
            fid = group_faculty[gid]
            h = stable_hash(f"subject|{fid}|{label}")
            key = f"subject:dgtu:hash:{h}"
            if key not in subjects:
                subjects[key] = {"id": key, "sourceId": None, "name": label, "sourceRefs": [ref]}
            else:
                add_ref(subjects[key]["sourceRefs"], ref)
            return key

        def get_room(label: str, gid: int, ref: dict[str, str]) -> str | None:
            if not label:
                return None
            ids = audience_name_to_ids.get(label, [])
            if len(ids) == 1:
                rid = ids[0]
                key = f"room:dgtu:{rid}"
                if key not in rooms:
                    i = audience_catalog_index[rid]
                    rooms[key] = {
                        "id": key,
                        "sourceId": str(rid),
                        "label": label,
                        "number": None,
                        "buildingId": None,
                        "roomType": None,
                        "capacity": None,
                        "equipment": None,
                        "sourceRefs": [source_ref("source:dgtu:rasp-audiences", f"/data/{i}"), ref],
                    }
                else:
                    add_ref(rooms[key]["sourceRefs"], ref)
                return key
            # Ambiguous/no catalog ID: don't merge across groups/campuses.
            h = stable_hash(f"room|group:{gid}|{label}")
            key = f"room:dgtu:hash:{h}"
            if key not in rooms:
                rooms[key] = {
                    "id": key,
                    "sourceId": None,
                    "label": label,
                    "number": None,
                    "buildingId": None,
                    "roomType": None,
                    "capacity": None,
                    "equipment": None,
                    "sourceRefs": [ref],
                }
                if len(ids) > 1:
                    self.issue("warning", "AMBIGUOUS_ROOM_LABEL", f"Аудитория '{label}' соответствует нескольким ID каталога; создана контекстная запись.",
                               entity_type="rooms", entity_id=key, field="sourceId", source_refs=[ref])
            else:
                add_ref(rooms[key]["sourceRefs"], ref)
            return key

        for gid in sorted(group_items):
            r = schedule_results[gid]
            if r.status != 200 or not isinstance(r.json_data, dict):
                continue
            data = r.json_data.get("data") or {}
            rasp = data.get("rasp")
            info = data.get("info") or {}
            sid = f"source:dgtu:rasp-group:{gid}"
            if not isinstance(rasp, list):
                continue

            # Week types are source values; never infer ISO-week parity.
            for tw_idx, tw in enumerate(info.get("typesWeek") or []):
                if not isinstance(tw, dict):
                    continue
                raw_wid = tw.get("typeWeekID")
                if raw_wid is None:
                    continue
                wid = f"week:dgtu:{raw_wid}"
                label = str(tw.get("name") or tw.get("shortName") or "").strip() or None
                if wid not in week_types:
                    week_types[wid] = {
                        "id": wid,
                        "sourceId": str(raw_wid),
                        "label": label,
                        "sourceRefs": [source_ref(sid, f"/data/info/typesWeek/{tw_idx}")],
                    }
                else:
                    add_ref(week_types[wid]["sourceRefs"], source_ref(sid, f"/data/info/typesWeek/{tw_idx}"))

            if len(rasp) == 0:
                self.empty_group_ids.append(f"group:dgtu:{gid}")

            for i, row in enumerate(rasp):
                if not isinstance(row, dict):
                    self.issue("warning", "NON_OBJECT_LESSON", f"data.rasp[{i}] не объект; строка пропущена.",
                               entity_type="lessons", source_refs=[source_ref(sid, f"/data/rasp/{i}")])
                    continue
                ref = source_ref(sid, f"/data/rasp/{i}")
                original_subject_label = row.get("дисциплина")
                subject_label = str(original_subject_label or "").strip()
                subject_name, lesson_kind, label_subgroups = parse_lesson_label(subject_label)
                room_label = str(row.get("аудитория") or "").strip()
                teacher_id = get_teacher(row, gid, ref)
                subject_id = get_subject(subject_name, gid, ref)
                room_id = get_room(room_label, gid, ref)

                date = normalize_date(row.get("дата"))
                starts = normalize_time(row.get("начало"))
                ends = normalize_time(row.get("конец"))
                pair = positive_int(row.get("номерЗанятия"))
                if date:
                    dates.append(date)

                raw_week = row.get("типНедели")
                week_id = None
                if raw_week is not None:
                    week_id = f"week:dgtu:{raw_week}"
                    if week_id not in week_types:
                        week_types[week_id] = {
                            "id": week_id,
                            "sourceId": str(raw_week),
                            "label": None,
                            "sourceRefs": [ref],
                        }
                        self.issue("info", "UNKNOWN_WEEK_TYPE_LABEL", f"Тип недели {raw_week} встречен в строке, но его подпись не найдена в info.typesWeek.",
                                   entity_type="calendar", entity_id=week_id, field="label", source_refs=[ref])
                    else:
                        add_ref(week_types[week_id]["sourceRefs"], ref)

                raw_sub = row.get("номерПодгруппы")
                eff_sub: str | None = None
                try:
                    if raw_sub is not None and int(raw_sub) > 0:
                        eff_sub = str(int(raw_sub))
                except (TypeError, ValueError):
                    eff_sub = None
                field_sub = eff_sub
                label_sub = label_subgroups[0] if len(label_subgroups) == 1 else None
                if len(label_subgroups) > 1 or (field_sub and label_sub and field_sub != label_sub):
                    eff_sub = None
                    self.issue("warning", "AMBIGUOUS_SUBGROUP", "Неоднозначные либо противоречащие обозначения подгруппы; исходные данные сохранены.",
                               entity_type="lessons", field="participants", source_refs=[ref])
                elif not eff_sub:
                    eff_sub = label_sub
                subgroup_id = None
                if eff_sub:
                    origin = "sourceField" if field_sub else "lessonLabel"
                    if subgroup_numbers[gid].get(eff_sub) != "sourceField":
                        subgroup_numbers[gid][eff_sub] = origin
                    subgroup_id = f"subgroup:dgtu:{gid}:{eff_sub}"

                repl = row.get("замена")
                replacement_status = "unknown"
                if repl is True:
                    replacement_status = "replaced"
                elif repl is False:
                    replacement_status = "none"

                raw_code = row.get("код")
                source_id_value = str(raw_code) if raw_code is not None else None
                if raw_code is not None:
                    lesson_id = f"lesson:dgtu:group-{gid}:code-{raw_code}"
                    # A code may repeat for different dates/rows; disambiguate but keep sourceId.
                else:
                    lesson_id = f"lesson:dgtu:group-{gid}:hash:{stable_hash(json.dumps(row, ensure_ascii=False, sort_keys=True))}"
                if lesson_id in lesson_ids:
                    lesson_id += f":occurrence-{stable_hash(json.dumps(row, ensure_ascii=False, sort_keys=True))}"
                    if lesson_id in lesson_ids:
                        lesson_id += f":duplicate-{i}"
                    self.issue("warning", "REPEATED_SOURCE_CODE", "Повтор исходного ключа: наблюдение сохранено отдельно.", entity_type="lessons", entity_id=lesson_id, source_refs=[ref])
                lesson_ids.add(lesson_id)

                lesson = {
                    "id": lesson_id,
                    "sourceId": source_id_value,
                    "subjectId": subject_id,
                    "subjectLabel": original_subject_label,
                    "lessonType": lesson_kind,
                    "date": date,
                    "startsAt": starts,
                    "endsAt": ends,
                    "timezone": TIMEZONE,
                    "pairNumber": pair,
                    "weekTypeId": week_id,
                    "teacherIds": [teacher_id] if teacher_id else None,
                    "roomId": room_id,
                    "participants": [{
                        "groupId": f"group:dgtu:{gid}",
                        "subgroupId": subgroup_id,
                        "sourceSubgroupNumber": raw_sub,
                        "subgroupFromLabel": label_sub,
                        "effectiveSubgroupNumber": eff_sub,
                    }],
                    "sharedLesson": {"status": "unconfirmed", "sourceLinkId": None},
                    "replacement": {"status": replacement_status, "replacesLessonId": None, "comment": None},
                    "sourceRefs": [ref],
                }
                lessons.append(lesson)
                if starts and ends and ends <= starts:
                    self.issue("warning", "INVALID_TIME_INTERVAL", "Конец занятия не позже начала; исходное время сохранено.", entity_type="lessons", entity_id=lesson_id, source_refs=[ref])
                if date is None or starts is None or ends is None or pair is None:
                    self.issue("info", "INCOMPLETE_LESSON_TIME", "Строка занятия сохранена с неполной датой/временем/номером пары.",
                               entity_type="lessons", entity_id=lesson_id, field="date/startsAt/endsAt/pairNumber", source_refs=[ref])

        # Add discovered subgroup objects to each group.
        for gid, nums in subgroup_numbers.items():
            for n in sorted(nums, key=lambda x: int(x) if x.isdigit() else x):
                group_items[gid]["subgroups"].append({
                    "id": f"subgroup:dgtu:{gid}:{n}",
                    "number": n,
                    "studentCount": None,
                    "origin": nums[n],
                })

        calendar_items: list[dict[str, Any]] = []
        if week_types:
            calendar_refs = list({(ref["sourceId"], ref["pointer"]): ref for wt in week_types.values() for ref in wt["sourceRefs"]}.values())
            calendar_items.append({
                "id": "calendar:dgtu:2026-2027",
                "academicYear": ACADEMIC_YEAR,
                "timezone": TIMEZONE,
                "periods": [],
                "weekTypes": [
                    {"id": wt["id"], "sourceId": wt["sourceId"], "label": wt["label"]}
                    for wt in sorted(week_types.values(), key=lambda x: x["id"])
                ],
                "weekAssignments": [],
                "bellSchedules": [],
                "sourceRefs": calendar_refs,
            })

        # Report counts.
        counts = []
        for fid in TARGET_FACULTIES:
            gids = [gid for gid in group_items if group_faculty[gid] == fid]
            succ = [gid for gid in gids if self.schedule_status.get(gid) in ("ok", "empty")]
            empt = [gid for gid in gids if self.schedule_status.get(gid) == "empty"]
            fail = [gid for gid in gids if self.schedule_status.get(gid) == "failed"]
            rows_count = 0
            for gid in succ:
                root = schedule_results[gid].json_data or {}
                rr = ((root.get("data") or {}).get("rasp") or [])
                rows_count += len(rr) if isinstance(rr, list) else 0
            counts.append({
                "facultyId": f"faculty:dgtu:{fid}" if fid is not None else None,
                "groupsDiscovered": len(gids),
                "groupsRequested": len(gids),
                "groupsSucceeded": len(succ),
                "groupsEmpty": len(empt),
                "groupsFailed": len(fail),
                "lessonRows": rows_count,
            })

        missing_types = [
            {"entityType": "buildings", "reason": "Не найдено отдельного достоверного публичного источника привязки аудиторий к корпусам; не выводится из строки аудитории догадкой."},
            {"entityType": "equipment", "reason": "В использованных публичных API расписания нет подтверждённого состава оборудования аудиторий."},
            {"entityType": "teaching-load", "reason": "Расписание не считается нормативной учебной нагрузкой; официальный источник нагрузки этим сбором не использовался."},
            {"entityType": "availability", "reason": "Отсутствие пары не трактуется как доступность; явный источник ограничений не найден."},
        ]

        missing_faculties = [fid for fid in TARGET_FACULTIES if not any(group_faculty[g] == fid for g in group_items)]
        for fid in missing_faculties:
            self.issue("error", "FACULTY_NO_GROUPS", f"Для факультета {TARGET_FACULTIES[fid]} (ID {fid}) не обнаружено групп требуемого учебного года.",
                       entity_type="faculties", entity_id=f"faculty:dgtu:{fid}")

        complete = (
            not missing_faculties
            and self.limit_groups is None
            and all(self.schedule_status.get(gid) in ("ok", "empty") for gid in group_items)
            and not any(x["severity"] == "error" for x in self.issues)
        )

        return {
            "faculties": faculties,
            "groups": list(group_items.values()),
            "teachers": list(teachers.values()),
            "subjects": list(subjects.values()),
            "rooms": list(rooms.values()),
            "lessons": lessons,
            "calendar": calendar_items,
            "counts": counts,
            "missingTypes": missing_types,
            "complete": complete,
            "dateFrom": min(dates) if dates else None,
            "dateTo": max(dates) if dates else None,
        }

    def validate_refs(self, datasets: dict[str, list[dict[str, Any]]]) -> None:
        id_sets = {k: {x["id"] for x in v if "id" in x} for k, v in datasets.items()}
        for k, v in datasets.items():
            ids = [x.get("id") for x in v if "id" in x]
            if len(ids) != len(set(ids)):
                self.issue("error", "DUPLICATE_ID", f"Обнаружены повторяющиеся ID в {k}.", entity_type=k)

        source_ids = {s["id"] for s in self.sources}
        sources_by_id = {s["id"]: s for s in self.sources}
        for k, items in datasets.items():
            for item in items:
                for ref in item.get("sourceRefs", []):
                    if ref.get("sourceId") not in source_ids:
                        self.issue("error", "BROKEN_SOURCE_REF", f"Не существует sourceId {ref.get('sourceId')}",
                                   entity_type=k, entity_id=item.get("id"), field="sourceRefs")
                        continue
                    src = sources_by_id[ref["sourceId"]]
                    pointer = ref.get("pointer", "")
                    if pointer:
                        try:
                            value = self.raw_json_by_path[src["rawFile"]]
                            if not pointer.startswith("/"):
                                raise ValueError("Неверный JSON Pointer")
                            for part in pointer[1:].split("/"):
                                part = part.replace("~1", "/").replace("~0", "~")
                                value = value[int(part)] if isinstance(value, list) else value[part]
                        except (KeyError, ValueError, TypeError, IndexError):
                            self.issue("error", "BROKEN_JSON_POINTER", f"Не разрешается {pointer} в {src['rawFile']}.", entity_type=k, entity_id=item.get("id"), source_refs=[ref])

        faculty_ids = id_sets.get("faculties", set())
        subgroup_ids = {s["id"] for g in datasets.get("groups", []) for s in g.get("subgroups", [])}
        week_ids = {w["id"] for c in datasets.get("calendar", []) for w in c.get("weekTypes", [])}
        for group in datasets.get("groups", []):
            if group.get("facultyId") is not None and group.get("facultyId") not in faculty_ids:
                self.issue("error", "BROKEN_ENTITY_REF", "facultyId не найден.", entity_type="groups", entity_id=group["id"])

        for lesson in datasets.get("lessons", []):
            eid = lesson.get("id")
            if lesson.get("weekTypeId") is not None and lesson["weekTypeId"] not in week_ids:
                self.issue("error", "BROKEN_ENTITY_REF", "weekTypeId не найден.", entity_type="lessons", entity_id=eid)
            if lesson.get("subjectId") is not None and lesson["subjectId"] not in id_sets.get("subjects", set()):
                self.issue("error", "BROKEN_ENTITY_REF", "subjectId не найден.", entity_type="lessons", entity_id=eid, field="subjectId")
            if lesson.get("roomId") is not None and lesson["roomId"] not in id_sets.get("rooms", set()):
                self.issue("error", "BROKEN_ENTITY_REF", "roomId не найден.", entity_type="lessons", entity_id=eid, field="roomId")
            if lesson.get("teacherIds"):
                for tid in lesson["teacherIds"]:
                    if tid not in id_sets.get("teachers", set()):
                        self.issue("error", "BROKEN_ENTITY_REF", f"teacherId {tid} не найден.", entity_type="lessons", entity_id=eid, field="teacherIds")
            for p in lesson.get("participants", []):
                if p.get("subgroupId") is not None and p["subgroupId"] not in subgroup_ids:
                    self.issue("error", "BROKEN_ENTITY_REF", "subgroupId не найден.", entity_type="lessons", entity_id=eid)
                if p.get("groupId") not in id_sets.get("groups", set()):
                    self.issue("error", "BROKEN_ENTITY_REF", f"groupId {p.get('groupId')} не найден.", entity_type="lessons", entity_id=eid, field="participants")

    def run(self) -> Path:
        if self.out_dir.exists() or self.out_dir.with_suffix(".zip").exists():
            raise FileExistsError("Каталог результата или ZIP уже существует. Выберите новое имя --out; прежний снимок не удаляется.")
        self.raw_dir.mkdir(parents=True, exist_ok=True)

        groups_root, teachers_root, audiences_root, faculties_html = self.collect_base_sources()
        data = self.normalize(groups_root, teachers_root, audiences_root, faculties_html)

        datasets = {
            "faculties": data["faculties"],
            "groups": data["groups"],
            "teachers": data["teachers"],
            "subjects": data["subjects"],
            "rooms": data["rooms"],
            "lessons": data["lessons"],
            "calendar": data["calendar"],
        }
        self.validate_refs(datasets)

        for entity_type, items in datasets.items():
            write_json(self.out_dir / f"{entity_type}.json", envelope(self.dataset_id, entity_type, items))

        write_json(self.out_dir / "sources.json", envelope(self.dataset_id, "sources", self.sources))

        report = {
            "schemaVersion": SCHEMA_VERSION,
            "datasetId": self.dataset_id,
            "completeForRequestedScope": data["complete"] and not any(x["severity"] == "error" for x in self.issues),
            "countsByFaculty": data["counts"],
            "emptyGroupIds": sorted(self.empty_group_ids),
            "missingEntityTypes": data["missingTypes"],
            "issues": self.issues,
        }
        write_json(self.out_dir / "collection-report.json", report)

        finished_at = getattr(self, "capture_finished_at", None) or now_moscow()
        files_meta: list[dict[str, Any]] = []
        for path in sorted(self.out_dir.rglob("*")):
            if not path.is_file() or path.name == "manifest.json":
                continue
            rel = path.relative_to(self.out_dir).as_posix()
            item_count = None
            if path.suffix.lower() == ".json" and not rel.startswith("raw/"):
                try:
                    obj = json.loads(path.read_text("utf-8"))
                    if isinstance(obj, dict) and isinstance(obj.get("items"), list):
                        item_count = len(obj["items"])
                except Exception:
                    pass
            files_meta.append({"path": rel, "sha256": sha256_file(path), "itemCount": item_count})

        manifest = {
            "schemaVersion": SCHEMA_VERSION,
            "datasetId": self.dataset_id,
            "organization": "ДГТУ",
            "sourceUrl": BASE_SITE + "/",
            "academicYear": ACADEMIC_YEAR,
            "timezone": TIMEZONE,
            "captureStartedAt": self.started_at,
            "captureFinishedAt": finished_at,
            "facultyShortNames": [name for fid, name in TARGET_FACULTIES.items() if fid is not None],
            "observedDateRange": {"from": data["dateFrom"], "to": data["dateTo"]},
            "files": files_meta,
            "idRules": (
                "Используются реальные ID ДГТУ для факультетов, групп, преподавателей и аудиторий, когда они однозначно доступны. "
                "При отсутствии ID применяется SHA-256 от точного исходного обозначения и минимального контекста, чтобы не объединять неоднозначные сущности. "
                "Занятия не объединяются между групповыми запросами автоматически."
            ),
        }
        write_json(self.out_dir / "manifest.json", manifest)

        zip_path = self.out_dir.with_suffix(".zip")
        with zipfile.ZipFile(zip_path, "x", compression=zipfile.ZIP_DEFLATED) as zf:
            for path in sorted(self.out_dir.rglob("*")):
                if path.is_file():
                    zf.write(path, arcname=path.relative_to(self.out_dir).as_posix())
        return zip_path


def main() -> int:
    p = argparse.ArgumentParser(description="Сбор публичного расписания ДГТУ в JSON StudyFlow schema 0.1")
    p.add_argument("--out", default="dgtu-2026-2027", help="Каталог результата")
    p.add_argument("--workers", type=int, default=4, help="Параллельных запросов (1..8, по умолчанию 4)")
    p.add_argument("--limit-groups", type=int, default=None, help="Тестовый лимит групп; НЕ использовать для полного снимка")
    args = p.parse_args()
    if args.limit_groups is not None and args.limit_groups < 1:
        p.error("--limit-groups должен быть положительным")

    try:
        collector = Collector(Path(args.out).resolve(), args.workers, args.limit_groups)
        zip_path = collector.run()
        print(f"Готово: {collector.out_dir}")
        print(f"ZIP:    {zip_path}")
        return 0
    except KeyboardInterrupt:
        print("Остановлено пользователем.", file=sys.stderr)
        return 130
    except Exception as e:
        print(f"Ошибка: {e}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
