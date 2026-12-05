"""Build reproducible synthetic examples for the planner's JSON import forms."""

import argparse
import hashlib
import io
import json
import zipfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1] / "frontend" / "public" / "import-examples"
DATASET = "studyflow-synthetic-example"
DAY = "2026-10-05"
YEAR = "2026-2027"
GROUP = "Пример-21"
SUBJECT = "Пример: базы данных"
TEACHER = "Пример преподавателя"
ROOM = "Пример: аудитория 201"


def json_bytes(value):
    return (json.dumps(value, ensure_ascii=False, indent=2) + "\n").encode("utf-8")


def sha(content):
    return hashlib.sha256(content).hexdigest()


def document(kind, items):
    return {"schemaVersion": "0.1", "datasetId": DATASET, "entityType": kind, "items": items}


def templates():
    raw_lesson = {"date": DAY, "startsAt": "09:00", "endsAt": "10:30", "group": GROUP,
                  "subject": SUBJECT, "teacher": TEACHER, "room": ROOM}
    raw = json_bytes({"synthetic": True, "data": [raw_lesson]})
    catalog = {
        "groups": [{"id": "group:example", "name": GROUP, "facultyId": "faculty:example",
                    "academicYear": YEAR, "course": 2, "studentCount": 30, "subgroups": []}],
        "subjects": [{"id": "subject:example", "name": SUBJECT, "code": "DEMO-BD"}],
        "teachers": [{"id": "teacher:example", "sourceId": None, "displayName": TEACHER, "departmentName": "Пример кафедры"}],
        "rooms": [{"id": "room:example", "label": ROOM, "number": "201", "buildingId": None, "capacity": 35,
                   "roomType": "Практическая", "equipment": []}],
        "equipment": [{"id": "equipment:example", "name": "Пример оборудования"}],
    }

    snapshot = {
        **{kind: rows for kind, rows in catalog.items() if kind != "equipment"},
        "faculties": [{"id": "faculty:example", "shortName": "Пример факультета"}],
        "calendar": [{"id": "calendar:example",
                      "weekTypes": [{"id": "week:one", "sourceId": "1", "label": "Первая неделя"}],
                      "periods": [], "weekAssignments": [], "bellSchedules": []}],
        "lessons": [{"id": "lesson:example", "sourceId": "synthetic-row-1", "subjectId": "subject:example",
                     "subjectLabel": SUBJECT, "lessonType": {"sourceId": None, "label": "Практика", "code": "practice"},
                     "date": DAY, "startsAt": "09:00", "endsAt": "10:30", "timezone": "Europe/Moscow",
                     "pairNumber": 1, "weekTypeId": "week:one", "teacherIds": ["teacher:example"],
                     "roomId": "room:example",
                     "participants": [{"groupId": "group:example", "subgroupId": None, "sourceSubgroupNumber": 0,
                                       "subgroupFromLabel": None, "effectiveSubgroupNumber": None}],
                     "sharedLesson": {"status": "unconfirmed", "sourceLinkId": None},
                     "replacement": {"status": "unknown", "replacesLessonId": None, "comment": None}}],
    }
    files = {"raw/example.json": raw, "sources.json": json_bytes(document("sources", [
        {"id": "source:example", "rawFile": "raw/example.json", "sha256": sha(raw)}
    ]))}
    for kind, rows in snapshot.items():
        files[kind + ".json"] = json_bytes(document(kind, [
            {**row, "sourceRefs": [{"sourceId": "source:example", "pointer": "/data/0"}]} for row in rows
        ]))
    files["collection-report.json"] = json_bytes({
        "schemaVersion": "0.1", "datasetId": DATASET, "completeForRequestedScope": True, "issues": []
    })
    files["manifest.json"] = json_bytes({
        "schemaVersion": "0.1", "datasetId": DATASET, "academicYear": YEAR, "timezone": "Europe/Moscow",
        "files": [{"path": name, "sha256": sha(content), "itemCount": None} for name, content in sorted(files.items())],
    })
    archive = io.BytesIO()
    with zipfile.ZipFile(archive, "w") as out:
        for name, content in sorted(files.items()):
            info = zipfile.ZipInfo(f"schedule-json-example/{name}")
            out.writestr(info, content, compress_type=zipfile.ZIP_STORED)

    source_url = "https://example.invalid/studyflow/synthetic-example"
    return {
        "schedule-json-example.zip": archive.getvalue(),
        **{f"catalog/{kind}.json": json_bytes(document(kind, rows)) for kind, rows in catalog.items()},
        "study-plan-example.json": json_bytes({
            "schema": "studyflow-dgtu-plan-observation-0.1", "synthetic": True,
            "source": {"url": source_url, "sha256": sha(raw)},
            "groups": [{"name": GROUP, "source_group_id": "synthetic-group-21", "academic_year": YEAR}],
            "rows": [{"source_row_id": "synthetic-row-1",
                      "source_values": {"discipline": SUBJECT, "course": "2", "semester": "3",
                                        "profile": "Пример профиля", "lecture_hours": "4", "practice_hours": "24"},
                      "source_cells": [{"text": SUBJECT}]}],
        }),
        "observed-hours-example.json": json_bytes({
            "schema": "studyflow-observed-hours-estimate-1", "synthetic": True,
            "status": "approximation_from_observed_schedule",
            "snapshot": {"group": {"source_url": source_url, "source_sha256": sha(raw), "name_source": GROUP,
                                   "id": "synthetic-group-21"}, "metadata": {"academicYear": YEAR, "synthetic": True}},
            "period": {"from": DAY, "to": DAY}, "coverage": {"complete": False},
            "notice": "Синтетический пример, не данные ДГТУ.",
            "estimates": [{"subject_source": SUBJECT, "subgroup_source": "", "group_label_source": GROUP,
                           "observed_rows": 1, "estimated_academic_hours": 2,
                           "rows": [{"source_index": 0, "source": raw_lesson}]}],
        }),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="Check checked-in files without modifying them.")
    args = parser.parse_args()
    assets = templates()
    for filename, content in assets.items():
        path = ROOT / filename
        if args.check:
            if not path.is_file() or path.read_bytes() != content:
                parser.error(f"Missing or outdated: {path}")
        else:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
    print(f"{len(assets)} reproducible import examples.")


if __name__ == "__main__":
    main()
