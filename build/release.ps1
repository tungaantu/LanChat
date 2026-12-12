﻿<#
.SYNOPSIS
  Builds a release of LanChat: publish -> (optional) sign -> Defender scan -> checksums -> (optional) installer.

.DESCRIPTION
  Antivirus / SmartScreen friendly by construction. Everything here is standard, transparent packaging:
    * plain folder publish: NO single-file self-extraction, NO trimming tricks, NO packers/obfuscators
      (self-extracting or packed executables are a classic heuristic trigger for AV engines);
    * full version resources (company, product, description) from Directory.Build.props;
    * asInvoker manifest (never asks for admin);
    * Authenticode signing with a real certificate when one is configured (the only thing that
      actually builds SmartScreen reputation);
    * a local Microsoft Defender scan of the output so you know before you ship.

.PARAMETER FrameworkDependent
  Small build that needs the .NET 10 Desktop Runtime installed on each PC. Default is self-contained.

.PARAMETER CertThumbprint
  SHA-1 thumbprint of a code-signing certificate in CurrentUser\My or LocalMachine\My (OV/EV certificate).

.PARAMETER TrustedSigningMetadata
  Path to an Azure Trusted Signing metadata.json (requires the Trusted Signing dlib, see README).

.EXAMPLE
  ./build/release.ps1
  ./build/release.ps1 -CertThumbprint 0123456789ABCDEF0123456789ABCDEF01234567
#>
[CmdletBinding()]
param(
    [switch]$FrameworkDependent,
    [string]$CertThumbprint,
    [string]$TrustedSigningMetadata,
    [string]$TrustedSigningDlib,
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [switch]$SkipScan,
    # Workspace file shipped next to LanChat.exe so every installed PC joins the office internet sync.
    # Default: cloud\lanchat.cloud.json if it exists. Pass "" to build without one.
    [string]$CloudConfig
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
# (Windows PowerShell 5.1 has no $PSScriptRoot in parameter defaults, so the default is set here.)
if (-not $PSBoundParameters.ContainsKey('CloudConfig')) { $CloudConfig = Join-Path $root "cloud\lanchat.cloud.json" }
$dist = Join-Path $root "dist"
$out = Join-Path $dist "LanChat"
$env:DOTNET_NOLOGO = "1"; $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"

function Find-Dotnet {
    # Prefer an installation that actually has a .NET 10 SDK (a runtime-only dotnet on PATH can't build).
    $candidates = @((Get-Command dotnet -ErrorAction SilentlyContinue).Source,
                    (Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"),
                    (Join-Path $env:ProgramFiles "dotnet\dotnet.exe")) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -Unique
    foreach ($c in $candidates) {
        $sdks = & $c --list-sdks 2>$null
        if ($sdks | Where-Object { $_ -match '^10\.' }) { return $c }
    }
    throw ".NET 10 SDK not found. Install it from https://dotnet.microsoft.com/download"
}
function Find-SignTool {
    $kits = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    if (-not (Test-Path $kits)) { return $null }
    Get-ChildItem $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}

$dotnet = Find-Dotnet
Write-Host "==> Running tests" -ForegroundColor Cyan
& $dotnet test (Join-Path $root "tests\LanChat.Tests") -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Tests failed - not publishing." }

Write-Host "==> Publishing" -ForegroundColor Cyan
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
$selfContained = if ($FrameworkDependent) { "false" } else { "true" }
& $dotnet publish (Join-Path $root "src\LanChat.App\LanChat.App.csproj") -c Release -r win-x64 `
    --self-contained $selfContained -p:PublishSingleFile=false -p:DebugType=none -p:GenerateDocumentationFile=false -o $out -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

if ($CloudConfig -and (Test-Path $CloudConfig)) {
    Copy-Item $CloudConfig (Join-Path $out "lanchat.cloud.json")
    Write-Host "    included internet-sync workspace from $CloudConfig" -ForegroundColor Green
} else {
    Write-Host "    no internet-sync workspace included (LAN only until users paste a workspace code)" -ForegroundColor Yellow
}

# ---- signing (optional, recommended) ----
$ours = Get-ChildItem $out -Include "LanChat.exe", "LanChat.dll", "LanChat.Core.dll" -Recurse
if ($CertThumbprint -or $TrustedSigningMetadata) {
    $signtool = Find-SignTool
    if (-not $signtool) { throw "signtool.exe not found - install the Windows 10/11 SDK (Signing Tools)." }
    Write-Host "==> Signing $($ours.Count) file(s)" -ForegroundColor Cyan
    foreach ($f in $ours) {
        if ($TrustedSigningMetadata) {
            & $signtool sign /v /fd SHA256 /tr $TimestampUrl /td SHA256 /dlib $TrustedSigningDlib /dmdf $TrustedSigningMetadata $f.FullName
        } else {
            & $signtool sign /v /fd SHA256 /tr $TimestampUrl /td SHA256 /sha1 $CertThumbprint $f.FullName
        }
        if ($LASTEXITCODE -ne 0) { throw "Signing failed for $($f.Name)" }
    }
} else {
    Write-Warning "Not code-signed. SmartScreen will show 'Windows protected your PC' for downloaded copies. See README > Antivirus & SmartScreen."
}

# ---- Defender scan ----
$mp = Join-Path $env:ProgramFiles "Windows Defender\MpCmdRun.exe"
if (-not $SkipScan) {
    if (Test-Path $mp) {
        Write-Host "==> Microsoft Defender scan of $out" -ForegroundColor Cyan
        & $mp -Scan -ScanType 3 -File $out -DisableRemediation | Out-Host
        if ($LASTEXITCODE -eq 2) { throw "Defender reported a detection - investigate before shipping (and submit a false-positive report if it is one)." }
        elseif ($LASTEXITCODE -ne 0) { Write-Warning "Defender scan returned exit code $LASTEXITCODE (scan may need an elevated prompt)." }
        else { Write-Host "    no threats found" -ForegroundColor Green }
    } else { Write-Warning "MpCmdRun.exe not found - skipped Defender scan." }
}

# ---- checksums ----
$sumFile = Join-Path $dist "SHA256SUMS.txt"
Get-ChildItem $out -File -Recurse | ForEach-Object {
    "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($out.Length + 1)
} | Set-Content $sumFile -Encoding ascii

# ---- installer (optional) ----
$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if ($iscc) {
    Write-Host "==> Building installer" -ForegroundColor Cyan
    $ver = ([xml](Get-Content (Join-Path $root "Directory.Build.props"))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    & $iscc "/DAppVersion=$ver" "/DSourceDir=$out" "/O$dist" (Join-Path $root "installer\LanChat.iss")
    if ($LASTEXITCODE -ne 0) { throw "Installer build failed." }
    $setup = Get-ChildItem $dist -Filter "LanChat-Setup-*.exe" | Select-Object -First 1
    if ($setup -and ($CertThumbprint -or $TrustedSigningMetadata)) {
        $signtool = Find-SignTool
        if ($TrustedSigningMetadata) { & $signtool sign /fd SHA256 /tr $TimestampUrl /td SHA256 /dlib $TrustedSigningDlib /dmdf $TrustedSigningMetadata $setup.FullName }
        else { & $signtool sign /fd SHA256 /tr $TimestampUrl /td SHA256 /sha1 $CertThumbprint $setup.FullName }
    }
    if ($setup -and -not $SkipScan -and (Test-Path $mp)) { & $mp -Scan -ScanType 3 -File $setup.FullName -DisableRemediation | Out-Host }
} else {
    Write-Host "Inno Setup 6 not found - skipped installer (https://jrsoftware.org/isinfo.php). The folder dist\LanChat is ready to zip or copy." -ForegroundColor Yellow
}

$size = "{0:N1} MB" -f ((Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB)
Write-Host "==> Done: $out ($size)" -ForegroundColor Green
