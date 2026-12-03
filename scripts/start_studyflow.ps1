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
$project = 'studyflow'
$web = 'http://127.0.0.1:8080'
$keys = @('POSTGRES_PASSWORD', 'DISPATCHER_PASSWORD', 'STUDENT_PASSWORD', 'PUBLICATION_KEY')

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

foreach ($key in $keys) {
    if (Test-Path -LiteralPath "Env:$key") {
        throw "Переменная $key в PowerShell может перекрыть .env. Уберите её из текущего окна и повторите запуск."
    }
}

if (-not (Test-Path -LiteralPath $envPath)) {
    if ($CheckOnly) { throw 'Нет .env. Обычный запуск создаст его только для чистой установки.' }
    $volumes = & docker volume ls --filter "label=com.docker.compose.project=$project" --quiet 2>$null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить, существуют ли базы StudyFlow. Файл .env не создан.' }
    if ($volumes) { throw 'Найдены прежние базы, но нет .env. Восстановите прежний .env из своей резервной копии; новые пароли не откроют старые базы.' }

    $lines = foreach ($key in $keys) { "$key=$(New-StudyFlowSecret)" }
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
if ($CheckOnly) {
    Write-Host 'Конфигурация локального запуска проверена. Контейнеры не запускались.'
    return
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
        Write-Host "StudyFlow запущен: $web/"
        if ($OpenBrowser) { Start-Process "$web/" }
        return
    }
    Start-Sleep -Seconds 2
} while ($clock.Elapsed.TotalSeconds -lt $ReadyTimeoutSec)

throw "Не ответили: $($notReady -join ', '). Контейнеры оставлены для диагностики: docker compose ps; docker compose logs --tail 80."
