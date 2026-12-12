<#
.SYNOPSIS
  Closes all LanChat test accounts, deletes their profiles and empties the test internet-sync workspace.
  Your real LanChat profile and the real "Office" workspace are not touched.
#>
[CmdletBinding()]
param([switch]$KeepCloud)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot

$procs = Get-CimInstance Win32_Process -Filter "Name='LanChat.exe'" | Where-Object { $_.CommandLine -match '--profile\s+"?test-' }
foreach ($p in $procs) { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
Write-Host "closed $(@($procs).Count) test window(s)"
Start-Sleep -Milliseconds 800

$profiles = Join-Path $env:LOCALAPPDATA "LanChat\profiles"
if (Test-Path $profiles) {
    $dirs = Get-ChildItem $profiles -Directory -Filter "test-*"
    $dirs | Remove-Item -Recurse -Force
    Write-Host "deleted $(@($dirs).Count) test profile(s)"
}

$cfgFile = Join-Path $here "test-workspace.json"
if (-not $KeepCloud -and (Test-Path $cfgFile)) {
    $cfg = Get-Content $cfgFile -Raw | ConvertFrom-Json
    if ($cfg.name -ne "Test") { throw "$cfgFile is not the test workspace - refusing to delete it." }
    # Workspace path = HKDF-SHA256(secret, info "lanchat-cloud-path")[0..16] as hex (same as the app).
    $zero = New-Object byte[] 32
    $prk = (New-Object Security.Cryptography.HMACSHA256 (, $zero)).ComputeHash([Text.Encoding]::UTF8.GetBytes($cfg.secret))
    $info = [Text.Encoding]::UTF8.GetBytes("lanchat-cloud-path") + [byte]1
    $okm = (New-Object Security.Cryptography.HMACSHA256 (, $prk)).ComputeHash($info)
    $ws = -join ($okm[0..15] | ForEach-Object { $_.ToString("x2") })
    # Keep the workspace settings (cfg: e.g. the file store address from cloud\setup-files.ps1).
    $keep = (Invoke-WebRequest -UseBasicParsing "$($cfg.url)/w/$ws/cfg.json").Content
    Invoke-RestMethod -Method Delete "$($cfg.url)/w/$ws.json" | Out-Null
    if ($keep -and $keep.Trim() -ne "null") {
        Invoke-RestMethod -Method Put "$($cfg.url)/w/$ws/cfg.json" -Body $keep -ContentType "application/json" | Out-Null
    }
    Write-Host "emptied the test workspace in Firebase (w/$ws), kept its settings"
}
Write-Host "done"
