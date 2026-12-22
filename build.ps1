param(
    [string]$OutFile = (Join-Path $PSScriptRoot 'TorProxy.exe')
)

$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    throw "csc.exe not found: $csc (install .NET Framework 4.x)"
}
if (Test-Path -LiteralPath $OutFile) {
    try {
        $stream = [IO.File]::Open($OutFile, 'Open', 'ReadWrite', 'None')
        $stream.Close()
    } catch {
        throw "Cannot overwrite $OutFile. Close the running TorProxy.exe first."
    }
}

$sources = @('TrayApp.cs', 'AppRouting.cs', 'SettingsForm.cs', 'DarkMenu.cs', 'BridgePool.cs') |
    ForEach-Object { Join-Path $PSScriptRoot $_ }

& $csc /nologo /target:winexe /optimize+ `
    "/win32icon:$(Join-Path $PSScriptRoot 'tray-on.ico')" `
    "/out:$OutFile" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll /r:System.Core.dll /r:System.Web.Extensions.dll `
    $sources

if ($LASTEXITCODE -ne 0) {
    throw "csc failed with exit code $LASTEXITCODE"
}
Write-Host "Built: $OutFile"
