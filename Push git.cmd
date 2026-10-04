@echo off
setlocal
cd /d "%~dp0"
set "GIT_HELPER_SELF=%~f0"
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -Command "$s=[IO.File]::ReadAllText($env:GIT_HELPER_SELF,[Text.Encoding]::UTF8); & ([scriptblock]::Create(($s -split '(?m)^# POWERSHELL-BEGIN\r?$',2)[1]))"
set "GIT_HELPER_EXIT=%ERRORLEVEL%"
if not "%GIT_HELPER_NO_PAUSE%"=="1" pause
exit /b %GIT_HELPER_EXIT%
# POWERSHELL-BEGIN
$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = $utf8
$OutputEncoding = $utf8
function Invoke-Git {
    param([string[]]$GitArgs)
    $result = & git @GitArgs
    if ($LASTEXITCODE -ne 0) { throw "Git завершился с ошибкой: git $($GitArgs -join ' ')" }
    return $result
}
try {
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) { throw 'Git не установлен или не добавлен в PATH.' }
    $root = Invoke-Git -GitArgs @('rev-parse', '--show-toplevel')
    Set-Location -LiteralPath $root
    $branch = Invoke-Git -GitArgs @('symbolic-ref', '--quiet', '--short', 'HEAD')
    $remote = & git config --get "branch.$branch.remote"
    if ($LASTEXITCODE -ne 0 -or -not $remote) { $remote = 'origin' }
    if ($remote -eq '.') { throw 'У ветки настроен локальный upstream. Настройте удалённый репозиторий.' }
    $remoteUrl = Invoke-Git -GitArgs @('remote', 'get-url', '--push', $remote)
    $mergeRef = & git config --get "branch.$branch.merge"
    if ($LASTEXITCODE -ne 0 -or -not $mergeRef) { $mergeRef = "refs/heads/$branch" }
    $conflicts = Invoke-Git -GitArgs @('diff', '--name-only', '--diff-filter=U')
    if ($conflicts) { throw 'Сначала разрешите конфликты Git.' }
    foreach ($state in @('MERGE_HEAD', 'CHERRY_PICK_HEAD', 'REVERT_HEAD', 'rebase-merge', 'rebase-apply')) {
        $statePath = Invoke-Git -GitArgs @('rev-parse', '--git-path', $state)
        if (Test-Path -LiteralPath $statePath) { throw 'Сначала завершите текущую операцию merge, rebase, cherry-pick или revert.' }
    }
    Invoke-Git -GitArgs @('add', '-A') | Out-Host
    $changedPaths = @(Invoke-Git -GitArgs @('-c', 'core.quotepath=false', 'diff', '--cached', '--name-only'))
    if ($changedPaths.Count -gt 0) {
        $lastChangeUtc = [DateTime]::MinValue
        foreach ($relativePath in $changedPaths) {
            $path = Join-Path $root $relativePath
            # Для удалённого файла используем время изменения ближайшей сохранившейся папки.
            while (-not (Test-Path -LiteralPath $path)) {
                $parent = Split-Path -Parent $path
                if (-not $parent -or $parent -eq $path) { throw "Не удалось определить время изменения: $relativePath" }
                $path = $parent
            }
            $modifiedUtc = (Get-Item -LiteralPath $path -Force).LastWriteTimeUtc
            if ($modifiedUtc -gt $lastChangeUtc) { $lastChangeUtc = $modifiedUtc }
        }
        $message = $lastChangeUtc.ToLocalTime().ToString('dd.MM HH:mm')
        Write-Host "Коммит: $message"
        Invoke-Git -GitArgs @('commit', '-m', $message) | Out-Host
    } else {
        Write-Host 'Новых изменений нет. Отправляю ранее созданные коммиты, если они есть.'
    }
    Invoke-Git -GitArgs @('push', '--set-upstream', $remote, "HEAD:$mergeRef") | Out-Host
    $commitDate = Invoke-Git -GitArgs @('log', '-1', '--format=%cd', '--date=format:%d.%m %H:%M')
    $commitName = Invoke-Git -GitArgs @('log', '-1', '--format=%s')
    $repoName = $remoteUrl -replace '^.*github\.com[:/]', '' -replace '\.git$', ''
    Write-Host "$commitDate Запушил репозиторий: $repoName"
    Write-Host "Коммит: $commitName"
    exit 0
} catch {
    Write-Host "Ошибка: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
