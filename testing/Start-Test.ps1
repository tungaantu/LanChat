<#
.SYNOPSIS
  Starts several LanChat test accounts on this one PC (see testing\README.md).

.DESCRIPTION
  Each account is a separate profile (its own identity, database and window) on its own ports, so the
  accounts talk to each other exactly like separate PCs. Test accounts never touch your real LanChat profile
  and never join the real "Office" internet-sync workspace.

  -Scenario Lan       2 accounts on the same LAN, internet sync off.
  -Scenario Internet  3 accounts: an office PC without internet, an office PC with LAN + internet (gateway)
                      and a home PC that only has internet (not on the office LAN). They use the separate
                      test workspace in testing\test-workspace.json.

  Running it again starts any account you closed (Exit from its tray icon) and brings the others forward.
#>
[CmdletBinding()]
param(
    [ValidateSet("Lan", "Internet")] [string]$Scenario = "Lan",
    [string[]]$Account,      # start only these (e.g. -Account home); default: all of the scenario
    [string]$Exe
)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
$root = Split-Path $here -Parent

if (-not $Exe) {
    # The most recently built copy in this folder (release or debug), else an installed one.
    $built = @(Get-Item (Join-Path $root "dist\LanChat\LanChat.exe") -ErrorAction SilentlyContinue) +
             @(Get-ChildItem (Join-Path $root "src\LanChat.App\bin") -Recurse -Filter LanChat.exe -ErrorAction SilentlyContinue)
    $Exe = ($built | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
    if (-not $Exe) {
        $Exe = @((Join-Path $env:LOCALAPPDATA "Programs\LanChat\LanChat.exe"),
                 (Join-Path $env:ProgramFiles "LanChat\LanChat.exe")) | Where-Object { Test-Path $_ } | Select-Object -First 1
    }
}
if (-not $Exe -or -not (Test-Path $Exe)) { throw "LanChat.exe not found. Build it (build\release.ps1) or install it first, or pass -Exe <path>." }

$testCloud = Join-Path $here "test-workspace.json"

# name, label, udp, tcp, peer, cloud, no-internet
$accounts = if ($Scenario -eq "Lan") {
    @(
        @{ Name = "lan1"; Label = "Test 1 (LAN)"; Udp = 45570; Tcp = 45571; Peer = "127.0.0.1:45580"; Cloud = "none"; NoNet = $false },
        @{ Name = "lan2"; Label = "Test 2 (LAN)"; Udp = 45580; Tcp = 45581; Peer = "127.0.0.1:45570"; Cloud = "none"; NoNet = $false }
    )
} else {
    @(
        @{ Name = "office";  Label = "Office PC - LAN only, no internet"; Udp = 45670; Tcp = 45671; Peer = "127.0.0.1:45680"; Cloud = $testCloud; NoNet = $true },
        @{ Name = "gateway"; Label = "Office PC - LAN + internet";        Udp = 45680; Tcp = 45681; Peer = "127.0.0.1:45670"; Cloud = $testCloud; NoNet = $false },
        @{ Name = "home";    Label = "Home PC - internet only";           Udp = 45690; Tcp = 45691; Peer = $null;             Cloud = $testCloud; NoNet = $false }
    )
}
if ($Scenario -eq "Internet" -and -not (Test-Path $testCloud)) { throw "$testCloud is missing." }

$n = $accounts.Count
for ($i = 0; $i -lt $n; $i++) {
    $a = $accounts[$i]
    if ($Account -and $Account -notcontains $a.Name) { continue }
    $argv = @("--profile", "test-$($a.Name)", "--label", "`"$($a.Label)`"", "--udp", $a.Udp, "--tcp", $a.Tcp,
              "--cloud", "`"$($a.Cloud)`"", "--tile", "$($i + 1)/$n")
    if ($a.Peer) { $argv += @("--peer", $a.Peer) }
    if ($a.NoNet) { $argv += "--no-internet" }
    Start-Process -FilePath $Exe -ArgumentList ($argv -join " ") | Out-Null
    Write-Host ("started  {0,-8} {1}" -f $a.Name, $a.Label)
    Start-Sleep -Milliseconds 700
}
Write-Host ""
Write-Host "First start of each account shows the setup screen: type any name (e.g. Asha, Meena, Dev)."
Write-Host "Close an account completely with right-click on its tray icon > Exit (the X only hides it)."
Write-Host "Using: $Exe"
