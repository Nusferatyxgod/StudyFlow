[CmdletBinding()]
param(
    [switch]$CheckOnly,
    [switch]$AllowDemoEnvironment,
    [switch]$OpenBrowser,
    [ValidateRange(10, 900)][int]$ReadyTimeoutSec = 180
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$composePath = Join-Path $root 'compose.yaml'
$envPath = Join-Path $root '.env'
$samplePath = Join-Path $root '.env.example'
$releasePath = Join-Path $root 'compose.release.yaml'
$archivePath = Join-Path $root 'database/snapshots/dgtu-2026-11-09.named.jsonl.gz'
$seedPending = Join-Path $root '.studyflow-release-seed.pending'
$project = 'studyflow'
$web = 'http://127.0.0.1:8080'
$keys = @('POSTGRES_PASSWORD', 'DISPATCHER_PASSWORD', 'STUDENT_PASSWORD', 'PUBLICATION_KEY')
$starterKeys = @('ADMIN_PASSWORD', 'RELEASE_STUDENT2_PASSWORD', 'RELEASE_STUDENT3_PASSWORD',
    'RELEASE_TEACHER1_PASSWORD', 'RELEASE_TEACHER2_PASSWORD', 'RELEASE_TEACHER3_PASSWORD')

function New-StudyFlowSecret {
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    return [BitConverter]::ToString($bytes).Replace('-', '').ToLowerInvariant()
}

if (-not (Test-Path -LiteralPath $composePath -PathType Leaf) -or
    -not (Test-Path -LiteralPath $samplePath -PathType Leaf)) {
    throw 'Запустите скрипт из полной копии StudyFlow: не найден compose.yaml или .env.example.'
}
if (-not (Get-Command docker -CommandType Application -ErrorAction SilentlyContinue)) {
    throw 'Не найден Docker CLI. Установите Docker Desktop, запустите его и откройте новое окно PowerShell.'
}
if ($env:DOCKER_HOST) {
    throw 'DOCKER_HOST переопределяет подключение к Docker. Уберите переменную из текущего PowerShell для локального запуска.'
}
$endpoint = & docker context inspect --format '{{.Endpoints.docker.Host}}' 2>$null
if ($LASTEXITCODE -ne 0 -or ("$endpoint".Trim() -notmatch '^npipe:/{4}\./pipe/[^/]+$')) {
    throw 'Выберите локальный контекст Docker Desktop для Windows. Этот скрипт не запускает StudyFlow на удалённом Docker.'
}
$engineOs = & docker info --format '{{.OSType}}' 2>$null
if ($LASTEXITCODE -ne 0 -or "$engineOs".Trim() -ne 'linux') {
    throw 'Откройте Docker Desktop и дождитесь запуска движка Linux-контейнеров.'
}
& docker compose version --short *> $null
if ($LASTEXITCODE -ne 0) { throw 'Не найден Docker Compose v2. Обновите Docker Desktop.' }

foreach ($key in ($keys + $starterKeys + @('RELEASE_STARTER_ACCOUNTS'))) {
    if (Test-Path -LiteralPath "Env:$key") {
        throw "Переменная $key в PowerShell может перекрыть .env. Уберите её из текущего окна и повторите запуск."
    }
}

if (-not (Test-Path -LiteralPath $envPath)) {
    if ($CheckOnly) { throw 'Нет .env. Обычный запуск создаст его только для чистой установки.' }
    $volumes = & docker volume ls --filter "label=com.docker.compose.project=$project" --quiet 2>$null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить, существуют ли базы StudyFlow. Файл .env не создан.' }
    if ($volumes) { throw 'Найдены прежние базы, но нет .env. Восстановите прежний .env из своей резервной копии; новые пароли не откроют старые базы.' }

    $newKeys = $keys
    $hasRelease = Test-Path -LiteralPath $releasePath -PathType Leaf
    if ($hasRelease) { $newKeys += $starterKeys }
    $lines = @(foreach ($key in $newKeys) { "$key=$(New-StudyFlowSecret)" })
    if ($hasRelease) { $lines += 'RELEASE_STARTER_ACCOUNTS=true' }
    $stream = [IO.File]::Open($envPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $encoded = [Text.Encoding]::UTF8.GetBytes(($lines -join "`n") + "`n")
        $stream.Write($encoded, 0, $encoded.Length)
    } finally {
        $stream.Dispose()
    }
    Write-Host 'Создан новый .env со случайными паролями. Пароли не выводятся.'
}
if (-not (Test-Path -LiteralPath $envPath -PathType Leaf)) { throw '.env должен быть файлом.' }

$compose = @('compose', '--project-directory', $root, '--file', $composePath, '--env-file', $envPath, '--project-name', $project)
if (Test-Path -LiteralPath $releasePath -PathType Leaf) { $compose += @('--file', $releasePath) }
# Keep Compose's interpolated secrets in memory, not stdout or a temporary file.
$rawConfig = & docker @compose config --format json 2>$null
if ($LASTEXITCODE -ne 0) {
    throw 'Docker Compose не смог прочитать настройки. Проверьте .env и compose.yaml, не отправляйте содержимое .env в чат.'
}
try { $config = ($rawConfig -join "`n") | ConvertFrom-Json } catch { throw 'Docker Compose вернул конфигурацию в неожиданном формате.' }
if (-not $config.services -or -not $config.services.web) { throw 'В конфигурации отсутствует сервис web.' }

$webPort = $false
foreach ($service in $config.services.PSObject.Properties) {
    $spec = $service.Value
    if ($spec.PSObject.Properties['network_mode'] -and $spec.network_mode -eq 'host') {
        throw "Сервис $($service.Name) использует сеть хоста. Локальный запуск остановлен."
    }
    if (-not $spec.PSObject.Properties['ports']) { continue }
    foreach ($port in $spec.ports) {
        $hostIp = $port.PSObject.Properties['host_ip']
        if (-not $hostIp -or $hostIp.Value -notin @('127.0.0.1', '::1')) {
            throw "Порт сервиса $($service.Name) не ограничен localhost. Локальный запуск остановлен."
        }
        if ($service.Name -eq 'web' -and $hostIp.Value -eq '127.0.0.1' -and "$($port.published)" -eq '8080') {
            $webPort = $true
        }
    }
}
if (-not $webPort) { throw 'Не найден локальный адрес StudyFlow 127.0.0.1:8080 в настройках Docker Compose.' }

try {
    $effective = [ordered]@{
        POSTGRES_PASSWORD = [string]$config.services.'catalog-db'.environment.POSTGRES_PASSWORD
        DISPATCHER_PASSWORD = [string]$config.services.identity.environment.Bootstrap__DispatcherPassword
        STUDENT_PASSWORD = [string]$config.services.identity.environment.Bootstrap__StudentPassword
        PUBLICATION_KEY = [string]$config.services.planning.environment.Publication__Key
    }
} catch {
    throw 'В конфигурации Docker Compose отсутствует одна из обязательных настроек доступа.'
}
$sample = @{}
foreach ($line in Get-Content -LiteralPath $samplePath -Encoding UTF8) {
    if ($line -match '^([A-Z_]+)=(.*)$') { $sample[$Matches[1]] = $Matches[2].Trim() }
}
$weak = @($keys | Where-Object {
    [string]::IsNullOrWhiteSpace($effective[$_]) -or $effective[$_].Length -lt 20 -or
    ($sample.ContainsKey($_) -and $effective[$_] -ceq $sample[$_])
})
if ($weak.Count -gt 0 -and -not $AllowDemoEnvironment) {
    throw "Найдены демонстрационные или короткие настройки ($($weak -join ', ')). Старые данные и .env не изменены. См. docs/windows-release.md."
}
if ($weak.Count -gt 0) { Write-Warning 'Разрешены старые тестовые настройки. Не используйте этот режим для рабочих данных.' }
$adminProperty = $config.services.identity.environment.PSObject.Properties['Bootstrap__AdminPassword']
$adminPassword = if ($adminProperty) { [string]$adminProperty.Value } else { '' }
if ($adminPassword -and ($adminPassword.Length -lt 20 -or $adminPassword.Length -gt 256 -or $adminPassword -in @($effective.Values))) {
    throw 'Для ADMIN_PASSWORD укажите отдельный случайный пароль от 20 до 256 символов. Настройки и данные не изменены.'
}
if ($CheckOnly) {
    Write-Host 'Конфигурация локального запуска проверена. Контейнеры не запускались.'
    return
}

$seedArchive = $false
if (Test-Path -LiteralPath $releasePath -PathType Leaf) {
    $expectedArchive = '6ac372719849034b7a73b6c35ad95975b523092755cfec8bfd0ebf5b3f6fa9dd'
    if (-not (Test-Path -LiteralPath $archivePath -PathType Leaf) -or
        (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash -ine $expectedArchive) {
        throw 'Нет полного снимка ДГТУ или его SHA-256 не совпадает. Распакуйте проверенный комплект заново.'
    }
    # The marker lets a genuinely fresh installation resume after an interrupted seed.
    # An existing volume without this marker is never eligible, even if it is on revision zero.
    $envFingerprint = (Get-FileHash -LiteralPath $envPath -Algorithm SHA256).Hash
    $publicVolumes = & docker volume ls --filter "label=com.docker.compose.project=$project" --filter "label=com.docker.compose.volume=published-data" --quiet
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось определить, есть ли прежнее расписание. Загрузка снимка отменена.' }
    if (-not $publicVolumes -and -not (Test-Path -LiteralPath $seedPending)) {
        [IO.File]::WriteAllText($seedPending, $envFingerprint, [Text.Encoding]::ASCII)
    }
    if (Test-Path -LiteralPath $seedPending -PathType Leaf) {
        $seedArchive = ((Get-Content -Raw -LiteralPath $seedPending).Trim() -ceq $envFingerprint)
    }
}

& docker @compose up --build -d
if ($LASTEXITCODE -ne 0) { throw 'Сборка или запуск завершились с ошибкой. Существующие тома не удалялись.' }

$health = [ordered]@{
    Catalog = 'http://127.0.0.1:5101/health/ready'
    Planning = 'http://127.0.0.1:5102/health/ready'
    PublishedSchedule = 'http://127.0.0.1:5103/health/ready'
    Identity = 'http://127.0.0.1:5104/health/ready'
    Web = "$web/"
    Public = "$web/api/public/groups"
}
$clock = [Diagnostics.Stopwatch]::StartNew()
do {
    $notReady = @()
    foreach ($item in $health.GetEnumerator()) {
        try {
            $response = Invoke-WebRequest -Uri $item.Value -UseBasicParsing -TimeoutSec 3
            if ($response.StatusCode -ne 200) { $notReady += $item.Key }
        } catch { $notReady += $item.Key }
    }
    if ($notReady.Count -eq 0) {
        if ($seedArchive) {
            Write-Host 'Загружаю справочники из того же архива ДГТУ...'
            & docker @compose run --rm --no-deps release-archive python /release/seed.py seed-catalog /release/dgtu.jsonl.gz --fresh-local
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось заполнить справочники. Повторный запуск продолжит импорт без перезаписи уже добавленных записей.' }
            $publication = Invoke-RestMethod -Uri "$web/api/public/version" -TimeoutSec 10
            if ($publication.revision -eq 0) {
                Write-Host 'Загружаем полный снимок ДГТУ от 9 ноября 2026 года (338 628 строк)...'
                & docker @compose run --rm --no-deps release-archive
                if ($LASTEXITCODE -ne 0) { throw 'Загрузка снимка прервана. Повторите запуск: существующая публикация не будет заменена.' }
                $imported = Invoke-RestMethod -Uri "$web/api/public/search?kind=groups&page=1" -TimeoutSec 30
                if ($imported.total -ne 338628) { throw 'Проверка количества строк после загрузки архива не прошла.' }
                Write-Host 'Полное расписание ДГТУ загружено и готово к просмотру.'
            } else {
                Write-Host 'В базе есть публикация. Полный снимок её не заменяет.'
            }
            Remove-Item -LiteralPath $seedPending -Force -ErrorAction Stop
        }
        Write-Host "StudyFlow запущен: $web/"
        $starter = $config.services.identity.environment.PSObject.Properties['Starter__Enabled']
        if ($starter -and [string]$starter.Value -eq 'true') {
            Write-Host 'Семь стартовых учёток. Пароли в локальном .env; см. docs/windows-release.md.'
        }
        if ($OpenBrowser) { Start-Process "$web/" }
        return
    }
    Start-Sleep -Seconds 2
} while ($clock.Elapsed.TotalSeconds -lt $ReadyTimeoutSec)

throw "Не ответили: $($notReady -join ', '). Контейнеры оставлены для диагностики: docker compose ps; docker compose logs --tail 80."
