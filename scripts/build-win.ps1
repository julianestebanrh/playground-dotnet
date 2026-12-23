# Builds Playground .NET for Windows (self-contained folder + zip). Requires the .NET 10 SDK.
# Usage: pwsh scripts/build-win.ps1 [-Rid win-x64|win-arm64] [-Version 1.2.3]
# -Version (or VERSION) stamps the app (releases pass the tag without its "v"; default 1.0.0).
param([string]$Rid = "win-x64", [string]$Version = $env:VERSION)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root "dist/$Rid"
if (-not $Version) { $Version = "1.0.0" }
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Path $out | Out-Null

Write-Host "▸ Publishing $Rid…"
dotnet publish "$root/src/Playground.App" -c Release -r $Rid --self-contained true `
  -p:PublishReadyToRun=true -p:DebugType=none -p:DebugSymbols=false "-p:Version=$Version" -o "$out/app" -v q -nologo
if ($LASTEXITCODE -ne 0) { throw "publish failed" }

Compress-Archive -Path "$out/app/*" -DestinationPath "$out/PlaygroundDotNet-$Rid.zip" -Force
Write-Host "✔ $out/app/PlaygroundDotNet.exe"
Write-Host "✔ $out/PlaygroundDotNet-$Rid.zip"
Write-Host "Note: the native window uses WebView2 (preinstalled on Windows 11; on Windows 10 install the Evergreen runtime)."
