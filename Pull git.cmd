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
    $remoteUrl = Invoke-Git -GitArgs @('remote', 'get-url', $remote)
    $mergeRef = & git config --get "branch.$branch.merge"
    if ($LASTEXITCODE -ne 0 -or -not $mergeRef) { $mergeRef = "refs/heads/$branch" }
    if (Invoke-Git -GitArgs @('status', '--porcelain')) { throw 'Есть несохранённые изменения. Сначала запустите Push.cmd или сохраните их вручную.' }
    foreach ($state in @('MERGE_HEAD', 'CHERRY_PICK_HEAD', 'REVERT_HEAD', 'rebase-merge', 'rebase-apply')) {
        $statePath = Invoke-Git -GitArgs @('rev-parse', '--git-path', $state)
        if (Test-Path -LiteralPath $statePath) { throw 'Сначала завершите текущую операцию merge, rebase, cherry-pick или revert.' }
    }
    Invoke-Git -GitArgs @('pull', '--ff-only', $remote, $mergeRef) | Out-Host
    $commitDate = Invoke-Git -GitArgs @('log', '-1', '--format=%cd', '--date=format:%d.%m %H:%M')
    $repoName = $remoteUrl -replace '^.*github\.com[:/]', '' -replace '\.git$', ''
    Write-Host "$commitDate Получил репозиторий: $repoName"
    exit 0
} catch {
    Write-Host "Ошибка: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
