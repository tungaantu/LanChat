<#
.SYNOPSIS
  Creates (or reuses) a Firebase project for LanChat's internet sync and writes the workspace files.

.DESCRIPTION
  1. creates the Firebase project (skip with -UseExisting),
  2. creates its default Realtime Database in the chosen region,
  3. deploys database.rules.json,
  4. writes lanchat.cloud.json (shipped next to LanChat.exe by build\release.ps1) and invite.txt
     (the "LCC1." code people can paste in Settings > Internet sync).

  Requires Node.js and the Firebase CLI (npm i -g firebase-tools) and `firebase login`.
  Step 2 calls the same firebase-tools function that `firebase init database` uses, because the
  CLI only creates the *default* database through that interactive wizard.

  Keep lanchat.cloud.json / invite.txt private to your organisation: anyone holding the code can
  read and write the workspace (all content is still end-to-end encrypted between users).

.EXAMPLE
  ./cloud/setup-firebase.ps1 -ProjectId lanchat-acme-1234
  ./cloud/setup-firebase.ps1 -ProjectId my-lanchat-project -UseExisting -NewWorkspace -Name "Head office"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$ProjectId,
    [string]$Region = "asia-southeast1",          # us-central1 | europe-west1 | asia-southeast1
    [string]$Name = "Office",
    [switch]$UseExisting,
    [switch]$NewWorkspace                          # rotate the secret (everyone must get the new code / build)
)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
$instance = "$ProjectId-default-rtdb"
$dbUrl = if ($Region -eq "us-central1") { "https://$instance.firebaseio.com" } else { "https://$instance.$Region.firebasedatabase.app" }

if (-not (Get-Command firebase -ErrorAction SilentlyContinue)) { throw "Firebase CLI not found: npm install -g firebase-tools" }

if (-not $UseExisting) {
    Write-Host "==> Creating Firebase project $ProjectId" -ForegroundColor Cyan
    firebase projects:create $ProjectId --display-name "LanChat" --non-interactive
    if ($LASTEXITCODE -ne 0) { throw "Project creation failed." }
}

Write-Host "==> Creating the Realtime Database ($Region)" -ForegroundColor Cyan
$npmRoot = (npm root -g).Trim()
$js = @'
const [root, project, instance, region] = process.argv.slice(2);
const db = require(root + '/firebase-tools/lib/management/database');
const auth = require(root + '/firebase-tools/lib/auth');
const { requireAuth } = require(root + '/firebase-tools/lib/requireAuth');
(async () => {
  const acct = auth.getGlobalDefaultAccount();
  if (!acct) throw new Error('run "firebase login" first');
  await requireAuth({ user: acct.user, tokens: acct.tokens, project });
  const existing = await db.listDatabaseInstances(project, db.DatabaseLocation.ANY).catch(() => []);
  if (existing.some(i => i.name === instance)) { console.log('exists ' + instance); return; }
  const r = await db.createInstance(project, instance, region, db.DatabaseInstanceType.DEFAULT_DATABASE);
  console.log('created ' + r.databaseUrl);
})().catch(e => { console.error(e.message); process.exit(1); });
'@
$tmp = Join-Path ([IO.Path]::GetTempPath()) "lanchat-mkdb.js"
Set-Content $tmp $js -Encoding utf8
node $tmp $npmRoot $ProjectId $instance $Region
$ok = $LASTEXITCODE
Remove-Item $tmp -ErrorAction SilentlyContinue
if ($ok -ne 0) { throw "Could not create the database. Create it in the console (Build > Realtime Database > Create, locked mode) and re-run with -UseExisting." }

Write-Host "==> Deploying security rules" -ForegroundColor Cyan
Push-Location $here
try {
    firebase deploy --only database --project $ProjectId --non-interactive
    if ($LASTEXITCODE -ne 0) { throw "Rules deployment failed." }
} finally { Pop-Location }

$cfgPath = Join-Path $here "lanchat.cloud.json"
if ((Test-Path $cfgPath) -and -not $NewWorkspace) {
    $cfg = Get-Content $cfgPath -Raw | ConvertFrom-Json
    if ($cfg.url -ne $dbUrl) { throw "$cfgPath points at $($cfg.url). Use -NewWorkspace to replace it." }
    Write-Host "==> Keeping the existing workspace in $cfgPath" -ForegroundColor Yellow
} else {
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $secret = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
    $cfg = [ordered]@{ url = $dbUrl; secret = $secret; name = $Name }
    $cfg | ConvertTo-Json | Set-Content $cfgPath -Encoding utf8
    $cfg = Get-Content $cfgPath -Raw | ConvertFrom-Json
    Write-Host "==> Wrote $cfgPath" -ForegroundColor Green
}

$json = [ordered]@{ u = $cfg.url; s = $cfg.secret; n = $cfg.name } | ConvertTo-Json -Compress
$invite = "LCC1." + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
Set-Content (Join-Path $here "invite.txt") $invite -Encoding ascii
Write-Host "==> Workspace code written to $(Join-Path $here 'invite.txt')" -ForegroundColor Green
Write-Host "    Rebuild with build\release.ps1 to ship it inside the installer, or paste the code in Settings > Internet sync."
