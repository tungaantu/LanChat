<#
.SYNOPSIS
  Sets up (or updates) the LanChat file store: Cloudflare R2 bucket + D1 ledger + Worker, and registers workspaces.

.DESCRIPTION
  Files sent through the internet sync are stored in Cloudflare R2 behind a small Worker (cloud\files-worker).
  This script, safe to run again at any time:
    1. creates the R2 bucket "lanchat-files" (with a 16-day expiry rule) and the D1 database "lanchat-files",
    2. applies the D1 schema and deploys the Worker (5 GB storage cap, daily operation caps, hourly clean-up),
    3. registers the given workspaces with the Worker (Worker secret WORKSPACES = hashes of their file tokens),
    4. publishes the Worker address in each workspace (Firebase w/{ws}/cfg/f), so every PC starts using it.

  Needs Node.js and a Cloudflare login (`npx wrangler login`, or CLOUDFLARE_API_TOKEN).
  The 5 GB cap is enforced by the Worker itself; change QUOTA_BYTES in files-worker\wrangler.jsonc if needed.

.EXAMPLE
  ./cloud/setup-files.ps1
  ./cloud/setup-files.ps1 -Workspaces cloud\lanchat.cloud.json, testing\test-workspace.json
#>
[CmdletBinding()]
param(
    [string[]]$Workspaces,
    [string]$Wrangler    # e.g. "node C:\path\wrangler.js"; default: npx wrangler@4
)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
$root = Split-Path $here -Parent
$worker = Join-Path $here "files-worker"
if (-not $Workspaces) {
    $Workspaces = @((Join-Path $here "lanchat.cloud.json"), (Join-Path $root "testing\test-workspace.json")) | Where-Object { Test-Path $_ }
}

function Invoke-Wrangler {
    param([Parameter(ValueFromRemainingArguments)] [string[]]$Rest)
    $ErrorActionPreference = "Continue" # wrangler prints progress on stderr; only the exit code matters
    Push-Location $worker
    try {
        if ($Wrangler) { $parts = $Wrangler -split ' ', 2; & $parts[0] @($parts[1..9] | Where-Object { $_ }) @Rest }
        else { & npx --yes wrangler@4 @Rest }
        if ($LASTEXITCODE -ne 0) { throw "wrangler $($Rest -join ' ') failed" }
    } finally { Pop-Location }
}

function Get-Hkdf([string]$secret, [string]$info, [int]$len) {
    # HKDF-SHA256 with an all-zero salt, exactly like the app (CryptoUtil.Hkdf); len <= 32.
    $prk = (New-Object Security.Cryptography.HMACSHA256 (, (New-Object byte[] 32))).ComputeHash([Text.Encoding]::UTF8.GetBytes($secret))
    $okm = (New-Object Security.Cryptography.HMACSHA256 (, $prk)).ComputeHash([Text.Encoding]::UTF8.GetBytes($info) + [byte]1)
    return $okm[0..($len - 1)]
}
function ConvertTo-Hex([byte[]]$b) { -join ($b | ForEach-Object { $_.ToString("x2") }) }

Write-Host "==> R2 bucket" -ForegroundColor Cyan
$buckets = Invoke-Wrangler r2 bucket list 2>&1 | Out-String
if ($buckets -notmatch "name:\s+lanchat-files") { Invoke-Wrangler r2 bucket create lanchat-files --location apac }
$rules = Invoke-Wrangler r2 bucket lifecycle list lanchat-files 2>&1 | Out-String
if ($rules -notmatch "expire-16d") { Invoke-Wrangler r2 bucket lifecycle add lanchat-files expire-16d --expire-days 16 -y }

Write-Host "==> D1 ledger" -ForegroundColor Cyan
$cfgPath = Join-Path $worker "wrangler.jsonc"
$cfgText = Get-Content $cfgPath -Raw
if ($cfgText -match '"database_id": "DATABASE_ID"') {
    $out = Invoke-Wrangler d1 create lanchat-files --location apac 2>&1 | Out-String
    if ($out -notmatch '"database_id":\s*"([0-9a-f-]{36})"') { throw "Could not read the new D1 database id:`n$out" }
    $cfgText = $cfgText -replace '"database_id": "DATABASE_ID"', "`"database_id`": `"$($Matches[1])`""
    [IO.File]::WriteAllText($cfgPath, $cfgText)
}
Invoke-Wrangler d1 execute lanchat-files --remote --file schema.sql -y | Out-Null

Write-Host "==> Worker" -ForegroundColor Cyan
$deploy = Invoke-Wrangler deploy 2>&1 | Out-String
Write-Host $deploy
if ($deploy -notmatch '(https://lanchat-files\.[a-z0-9-]+\.workers\.dev)') { throw "Could not find the Worker address in the deploy output." }
$filesUrl = $Matches[1]

Write-Host "==> Registering workspaces" -ForegroundColor Cyan
$map = [ordered]@{}
$targets = @()
foreach ($f in $Workspaces) {
    $w = Get-Content $f -Raw | ConvertFrom-Json
    $ws = ConvertTo-Hex (Get-Hkdf $w.secret "lanchat-cloud-path" 16)
    $token = ConvertTo-Hex (Get-Hkdf $w.secret "lanchat-files-auth" 32)
    $sha = [Security.Cryptography.SHA256]::Create()
    $map[$ws] = ConvertTo-Hex $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($token))
    $targets += [pscustomobject]@{ Name = $w.name; Url = $w.url.TrimEnd('/'); Ws = $ws }
    Write-Host "    $($w.name): w/$ws"
}
$secretFile = Join-Path ([IO.Path]::GetTempPath()) ("lanchat-secrets-" + [guid]::NewGuid().ToString("N") + ".json")
try {
    [IO.File]::WriteAllText($secretFile, (@{ WORKSPACES = ($map | ConvertTo-Json -Compress) } | ConvertTo-Json -Compress))
    Invoke-Wrangler secret bulk $secretFile | Out-Null
} finally { Remove-Item $secretFile -ErrorAction SilentlyContinue }

Write-Host "==> Publishing the file store address in each workspace" -ForegroundColor Cyan
foreach ($t in $targets) {
    Invoke-RestMethod -Method Put -Uri "$($t.Url)/w/$($t.Ws)/cfg/f.json" -Body ("`"$filesUrl`"") -ContentType "application/json" | Out-Null
    Write-Host "    $($t.Name) -> $filesUrl"
}
Write-Host "==> Done. PCs pick up the file store within 30 minutes (or at their next start)." -ForegroundColor Green
