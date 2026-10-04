# Полный бэкап StudyFlow от 04.10.2026 22:42 (Москва)

`studyflow-full-backup.sfbackup` содержит исходные `catalog.dump`, `planning.dump`, `published.dump`, `identity.dump`, `manifest.json`, `README.txt` и `restore-verification.json`. Все четыре БД ранее восстановлены в отдельной PostgreSQL 17 без ошибок.

Архив зашифрован AES-256-GCM: полный Identity содержит хеши паролей и сеансы, а AGENTS.md запрещает коммитить секреты. Формат: ASCII `SFBAK1`, 12 байт nonce, 16 байт authentication tag, зашифрованный ZIP. SHA-256 зашифрованного файла указан в `SHA256SUMS.txt`.

Ключ хранится отдельно на рабочем столе:

`C:\Users\aavas\Desktop\StudyFlow_Ключ_бэкапа_2026-10-04_22-42-00.key`

Ключ необходим для восстановления. Храните его отдельно от репозитория; при переносе на другой компьютер переносите отдельно. Незашифрованный оригинал на рабочем столе сохранён.

## Расшифровка

Из корня проекта в PowerShell 7:

```powershell
pwsh -File scripts/decrypt_database_backup.ps1 `
  -Archive backups/2026-10-04_22-42-00/studyflow-full-backup.sfbackup `
  -KeyFile "$env:USERPROFILE/Desktop/StudyFlow_Ключ_бэкапа_2026-10-04_22-42-00.key" `
  -OutputDirectory "$env:USERPROFILE/Desktop/StudyFlow_Бэкап_расшифрованный_2026-10-04_22-42-00"
```

Папка результата должна быть новой. Скрипт сначала проверяет целостность зашифрованного архива и не подключается к рабочим БД. При проверке все семь расшифрованных файлов совпали с оригиналами по SHA-256.

Для проверки восстановимости расшифрованной копии:

```powershell
python scripts/verify_database_backup.py "$env:USERPROFILE/Desktop/StudyFlow_Бэкап_расшифрованный_2026-10-04_22-42-00"
```

Обычные `git pull` и `docker compose up --build -d` не восстанавливают этот бэкап и не заменяют текущие данные. Восстановление — отдельная операция. Согласованность обеспечена отдельно для каждой БД, общей атомарной точки четырёх БД нет.
