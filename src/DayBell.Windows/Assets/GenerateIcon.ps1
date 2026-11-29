$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'daybell.ico.base64'
$target = Join-Path $PSScriptRoot 'daybell.ico'
$encoded = (Get-Content -LiteralPath $source -Raw).Trim()
[System.IO.File]::WriteAllBytes($target, [System.Convert]::FromBase64String($encoded))
