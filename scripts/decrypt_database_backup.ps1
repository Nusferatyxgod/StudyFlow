# Требуется PowerShell 7. Расшифровывает копию, не изменяя рабочие БД.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][string]$KeyFile,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Папка результата уже существует. Укажите новую папку.' }
$data = [System.IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Archive).Path)
if ($data.Length -lt 34 -or [System.Text.Encoding]::ASCII.GetString($data, 0, 6) -ne 'SFBAK1') { throw 'Неизвестный формат архива.' }
$key = [Convert]::FromBase64String([System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $KeyFile).Path).Trim())
if ($key.Length -ne 32) { throw 'Ключ должен содержать 32 байта.' }
$nonce = [byte[]]$data[6..17]
$tag = [byte[]]$data[18..33]
$ciphertext = [byte[]]$data[34..($data.Length - 1)]
$plain = [byte[]]::new($ciphertext.Length)
$aes = [System.Security.Cryptography.AesGcm]::new($key, 16)
try { $aes.Decrypt($nonce, $ciphertext, $tag, $plain) }
finally { $aes.Dispose(); [Array]::Clear($key, 0, $key.Length) }
$stream = [System.IO.MemoryStream]::new($plain, $false)
try { [System.IO.Compression.ZipFile]::ExtractToDirectory($stream, [System.IO.Path]::GetFullPath($OutputDirectory)) }
finally { $stream.Dispose(); [Array]::Clear($plain, 0, $plain.Length) }
Write-Output "Бэкап расшифрован: $OutputDirectory"
