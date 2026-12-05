# Restore a StudyFlow snapshot. Replaces the databases included in its manifest.
[CmdletBinding()]
param(
    [string]$Folder,
    [string]$ProjectName
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Folder)) {
    throw 'Specify -Folder with a verified local backup. Restore replaces databases and is not part of installation.'
}
Set-Location (Split-Path $PSScriptRoot -Parent)
$manifest = Get-Content (Join-Path $Folder 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$legacy = @('catalog', 'planning', 'published', 'identity')
$current = $legacy + @('radar')
$seen = @()
foreach ($entry in $manifest.files) {
    $db = $entry.database
    if ($current -cnotcontains $db -or $seen -ccontains $db -or $entry.file -cne "$db.dump") {
        throw 'Invalid or duplicate database dump in manifest.'
    }
    $seen += $db
    $path = Join-Path $Folder $entry.file
    if ((Get-Item -LiteralPath $path).Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() -cne $entry.sha256) {
        throw "Invalid size or SHA-256: $($entry.file)"
    }
}
foreach ($db in $legacy) {
    if ($seen -cnotcontains $db) { throw "Missing database in manifest: $db" }
}

$composeArgs = @('compose')
if ($ProjectName) { $composeArgs += @('--project-name', $ProjectName) }
function Invoke-Compose {
    & docker @composeArgs @args
    if ($LASTEXITCODE -ne 0) { throw "Docker Compose failed: $($args -join ' ')" }
}

if ($seen -cnotcontains 'radar') {
    # Old Identity dumps can reuse numeric account IDs. Keep the matching Radar dump.
    $radarWasRunning = [bool](Invoke-Compose ps --status running -q radar)
    Invoke-Compose stop radar
    try {
        Invoke-Compose up -d --wait --wait-timeout 60 radar-db
        foreach ($table in @('radar_tasks','radar_assignments','radar_assignment_progress','radar_assignment_submissions')) {
            $hasTable = Invoke-Compose exec -T radar-db psql -XAt -v ON_ERROR_STOP=1 -U studyflow -d radar -c "SELECT to_regclass('public.$table') IS NOT NULL"
            if ($hasTable -eq 't') {
                $hasRows = Invoke-Compose exec -T radar-db psql -XAt -v ON_ERROR_STOP=1 -U studyflow -d radar -c "SELECT EXISTS (SELECT 1 FROM public.$table)"
                if ($hasRows -ne 'f') { throw 'Legacy snapshot has no Radar dump. Refusing to restore Identity while Radar contains tasks or assignments. Use a five-database snapshot or an isolated clean project.' }
            } elseif ($hasTable -ne 'f') {
                throw 'Could not verify the current Radar database.'
            }
        }
    } catch {
        if ($radarWasRunning) { Invoke-Compose start radar }
        throw
    }
    Write-Warning 'Legacy snapshot: Radar has no tasks and its database will not be overwritten.'
}

Invoke-Compose stop web catalog planning published identity radar
$dbServices = @($seen | ForEach-Object { "$_-db" })
Invoke-Compose up -d --wait --wait-timeout 90 @dbServices
$rollback = Join-Path 'backups' ('before-restore-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $rollback | Out-Null
try {
    foreach ($db in $seen) {
        Invoke-Compose exec -T "$db-db" pg_dump -U studyflow -d $db -Fc -f /tmp/before-restore.dump
        Invoke-Compose cp "${db}-db:/tmp/before-restore.dump" (Join-Path $rollback "$db.dump")
    }
    foreach ($db in $seen) {
        Invoke-Compose cp (Join-Path $Folder "$db.dump") "${db}-db:/tmp/restore.dump"
        Invoke-Compose exec -T "$db-db" pg_restore --list /tmp/restore.dump | Out-Null
    }
    foreach ($db in $seen) {
        Invoke-Compose exec -T "$db-db" dropdb -U studyflow --force $db
        Invoke-Compose exec -T "$db-db" createdb -U studyflow $db
        Invoke-Compose exec -T "$db-db" pg_restore --exit-on-error -U studyflow -d $db /tmp/restore.dump
    }
} catch { throw "Restore stopped; API services remain stopped. Rollback dumps: $rollback. $($_.Exception.Message)" }
Invoke-Compose up --build -d
Invoke-Compose restart web
Write-Output "Databases restored. Rollback dumps: $rollback"
