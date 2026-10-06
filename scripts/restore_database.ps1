# Восстанавливает снимок из Git, заменяя текущие базы. Нужен работающий Docker Desktop.
[CmdletBinding()]
param([string]$Folder = 'database/current')
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)
$manifest = Get-Content (Join-Path $Folder 'manifest.json') -Raw | ConvertFrom-Json
foreach ($entry in $manifest.files) {
    if ((Get-FileHash (Join-Path $Folder $entry.file)).Hash.ToLower() -ne $entry.sha256) { throw "Неверная SHA-256: $($entry.file)" }
}
function CheckExit { if ($LASTEXITCODE -ne 0) { throw 'Команда Docker завершилась с ошибкой.' } }
docker compose stop web catalog planning published identity
CheckExit
docker compose up -d catalog-db planning-db published-db identity-db
CheckExit
$rollback = Join-Path 'backups' ('before-restore-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $rollback | Out-Null
try {
    foreach ($entry in $manifest.files) {
        $db = $entry.database
        $container = "studyflow-$db-db-1"
        for ($attempt=0; $attempt -lt 30; $attempt++) {
            docker exec $container pg_isready -U studyflow -d $db | Out-Null
            if ($LASTEXITCODE -eq 0) { break }
            Start-Sleep -Seconds 1
        }
        CheckExit
        docker exec $container pg_dump -U studyflow -d $db -Fc -f /tmp/before-restore.dump
        CheckExit
        docker cp "${container}:/tmp/before-restore.dump" (Join-Path $rollback "$db.dump")
        CheckExit
    }
    foreach ($entry in $manifest.files) {
        $db = $entry.database
        $container = "studyflow-$db-db-1"
        docker cp (Join-Path $Folder $entry.file) "${container}:/tmp/restore.dump"
        CheckExit
        docker exec $container dropdb -U studyflow --force $db
        CheckExit
        docker exec $container createdb -U studyflow $db
        CheckExit
        docker exec $container pg_restore --exit-on-error -U studyflow -d $db /tmp/restore.dump
        CheckExit
    }
} catch { throw "Восстановление остановлено; API остаются выключены. Копии прежних баз: $rollback. $($_.Exception.Message)" }
docker compose up --build -d
CheckExit
docker compose restart web
CheckExit
Write-Output "Базы восстановлены. Прежние данные: $rollback. Сайт: http://localhost:8080"
