"""Создать поисковый указатель групп для подготовленных папок StudyFlow."""
import argparse
import csv
import json
from pathlib import Path


def main():
    arguments = argparse.ArgumentParser()
    arguments.add_argument('--snapshot', required=True, type=Path)
    arguments.add_argument('--parts', required=True, type=Path)
    args = arguments.parse_args()
    raw = args.snapshot.resolve()
    parts = args.parts.resolve()
    manifest = json.loads((raw / 'manifest.json').read_text(encoding='utf-8'))
    report = json.loads((parts / 'parts-report.json').read_text(encoding='utf-8'))
    groups = {str(item['groupId']): item for item in manifest['groups']}
    seen = set()
    result = []
    for part in report['parts']:
        root = (parts / part['directory']).resolve()
        if not root.is_relative_to(parts):
            raise ValueError('Путь части находится вне каталога результата.')
        payload = json.loads((root / 'groups.json').read_text(encoding='utf-8'))
        for item in payload['items']:
            source_id = str(item['sourceId'])
            if source_id in seen or source_id not in groups:
                raise ValueError(f'Группа {source_id} отсутствует в снимке или повторяется.')
            original = groups[source_id]
            if item['name'] != str(original['groupName'] or '').strip():
                raise ValueError(f'Название группы {source_id} отличается от источника.')
            seen.add(source_id)
            result.append({'groupId': int(source_id), 'groupName': item['name'], 'sourceGroupName': original['groupName'], 'faculty': original['faculty'], 'facultyId': original['facultyId'], 'sourceState': original['state'], 'sourceRows': original['lessonRows'], 'part': part['directory']})
    omitted = set(str(value) for value in report['omittedFailedGroupIds'])
    if seen | omitted != set(groups) or seen & omitted:
        raise ValueError('Покрытие групп в частях не совпадает со снимком.')
    for source_id in omitted:
        original = groups[source_id]
        result.append({'groupId': int(source_id), 'groupName': str(original['groupName'] or '').strip(), 'sourceGroupName': original['groupName'], 'faculty': original['faculty'], 'facultyId': original['facultyId'], 'sourceState': original['state'], 'sourceRows': original['lessonRows'], 'part': None})
    result.sort(key=lambda item: (item['faculty'] or '', item['groupName'], item['groupId']))
    json_file = parts / 'group-index.json'
    csv_file = parts / 'group-index.csv'
    if json_file.exists() or csv_file.exists():
        raise FileExistsError('Указатель уже существует; он не будет перезаписан.')
    with json_file.open('x', encoding='utf-8') as output:
        json.dump({'schema': 'studyflow-dgtu-group-index-1', 'sourceSnapshot': str(raw), 'groups': result}, output, ensure_ascii=False, indent=2)
    with csv_file.open('x', encoding='utf-8-sig', newline='') as output:
        writer = csv.writer(output, delimiter=';')
        writer.writerow(['ID группы', 'Группа', 'Факультет', 'ID факультета', 'Статус ответа', 'Строк источника', 'Папка StudyFlow'])
        for item in result:
            writer.writerow([item['groupId'], item['groupName'], item['faculty'], item['facultyId'], item['sourceState'], item['sourceRows'], item['part']])
    print(json.dumps({'groupsIndexed': len(result), 'missingParts': len(omitted), 'json': str(json_file), 'csv': str(csv_file)}, ensure_ascii=False))

if __name__ == '__main__':
    main()
