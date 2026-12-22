param(
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$template = Join-Path $root 'torrc.example'
$target = Join-Path $root 'torrc'

if (-not (Test-Path -LiteralPath $template)) {
    throw "torrc.example not found: $template"
}
if ((Test-Path -LiteralPath $target) -and -not $Force) {
    Write-Host "torrc already exists: $target"
    Write-Host 'Use -Force to overwrite it.'
    exit 1
}

$appDir = $root.Replace('\', '/')
$text = [IO.File]::ReadAllText($template)
$text = $text.Replace('__APP_DIR__', $appDir)
[IO.File]::WriteAllText($target, $text, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "Created: $target"
Write-Host 'If Tor is blocked in your network, add your WebTunnel bridges to torrc.'
