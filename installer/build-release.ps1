# Publishes the self-contained single-file exe and compiles the Inno Setup installer from it.
# Run from anywhere; paths below are relative to this script's own location.
param(
    [string]$DotnetExe = "dotnet",
    [string]$IsccExe = "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)

if (-not (Test-Path $IsccExe)) {
    $IsccExe = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
}

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $root "Metrix.App\Metrix.App.csproj"
$iss = Join-Path $root "installer\Metrix.iss"

Write-Output "Publishing self-contained single-file build..."
& $DotnetExe publish $csproj -c Release -r win-x64 --self-contained true
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

Write-Output "Compiling installer..."
& $IsccExe $iss
if ($LASTEXITCODE -ne 0) { throw "ISCC compile failed" }

Write-Output "Done. Installer: installer\output\Metrix-Setup.exe"
Write-Output "Portable exe:   Metrix.App\bin\Release\net10.0-windows\win-x64\publish\Metrix.App.exe"
