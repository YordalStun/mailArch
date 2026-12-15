<#
  Sets up the MailArch Forward Receiver on your Cloudflare account.

  What it does, in order:
    1. Makes sure Node.js is installed (Cloudflare's "wrangler" tool runs on it); offers to install it with winget.
    2. Signs you in to Cloudflare in your browser (wrangler login).
    3. Creates the storage bucket "mailarch-mail" (free R2 storage; skipped if it exists).
    4. Uploads the receiver (worker.js) as the Worker "mailarch-receiver".
    5. Creates a new random access token and stores it in the Worker as the secret API_TOKEN.
    6. Writes the receiver's address and token to -OutFile, where MailArch picks them up.
  Then it opens Cloudflare's Email Routing page for the last step, which is done there:
  turn Email Routing on for your domain and send the catch-all address to the Worker.

  Running it again is safe. It replaces the token, so MailArch must be given the new one (it is,
  automatically, when MailArch started the script).
#>
param(
    [string]$OutFile = "",
    [switch]$KeepToken
)

# Native tools report errors through exit codes; with "Stop", Windows PowerShell would treat
# anything they print to stderr (progress, warnings) as fatal.
$ErrorActionPreference = "Continue"
Set-Location -LiteralPath $PSScriptRoot
$Host.UI.RawUI.WindowTitle = "MailArch: set up Cloudflare receiver"
$wrangler = "wrangler@4"

function Step($text) { Write-Host ""; Write-Host "== $text" -ForegroundColor Cyan }
function Fail($text) {
    Write-Host ""; Write-Host $text -ForegroundColor Red
    Read-Host "Press Enter to close"
    exit 1
}
function Npx { & npx.cmd --yes $wrangler @args | Out-Host; return $LASTEXITCODE }

Write-Host "MailArch Forward Receiver setup" -ForegroundColor White
Write-Host "Nothing is charged: Workers, R2 (up to 10 GB) and Email Routing are free on Cloudflare."

# 1. Node.js
Step "Checking for Node.js"
if (-not (Get-Command npx.cmd -ErrorAction SilentlyContinue)) {
    Write-Host "Node.js is not installed. Cloudflare's setup tool needs it."
    $answer = Read-Host "Install Node.js LTS now with winget? (Y/n)"
    if ($answer -match '^(n|no)$') { Fail "Install Node.js from https://nodejs.org, then run this again." }
    winget install -e --id OpenJS.NodeJS.LTS --accept-package-agreements --accept-source-agreements
    $env:Path = [Environment]::GetEnvironmentVariable("Path", "Machine") + ";" + [Environment]::GetEnvironmentVariable("Path", "User")
    if (-not (Get-Command npx.cmd -ErrorAction SilentlyContinue)) { Fail "Node.js did not install. Install it from https://nodejs.org, then run this again." }
}
Write-Host "Node.js $(& node --version) found."

# 2. Sign in
Step "Signing in to Cloudflare"
& npx.cmd --yes $wrangler whoami --json *> $null
if ($LASTEXITCODE -ne 0) {
    Write-Host "Your browser opens. Sign in to Cloudflare (or create a free account) and click Allow."
    if ((Npx login) -ne 0) { Fail "Cloudflare sign-in did not finish." }
}
& npx.cmd --yes $wrangler whoami

# 3. Storage
Step "Creating the storage bucket"
$out = & npx.cmd --yes $wrangler r2 bucket create mailarch-mail 2>&1 | Out-String
if ($LASTEXITCODE -ne 0 -and $out -notmatch "already exists|already own") {
    Write-Host $out
    if ($out -match "R2|enable|subscription|payment") {
        Write-Host "R2 may need to be turned on once in the dashboard (it stays free up to 10 GB)." -ForegroundColor Yellow
        Start-Process "https://dash.cloudflare.com/?to=/:account/r2/overview"
    }
    Fail "Could not create the bucket. Turn on R2 in the Cloudflare dashboard if asked, then run this again."
}
Write-Host "Bucket mailarch-mail is ready."

# 4. Upload
Step "Uploading the receiver"
$deploy = & npx.cmd --yes $wrangler deploy 2>&1 | Out-String
Write-Host $deploy
if ($LASTEXITCODE -ne 0) { Fail "Upload failed (see above)." }
$url = ([regex]::Match($deploy, 'https://[A-Za-z0-9.-]+\.workers\.dev')).Value
if (-not $url) {
    $url = Read-Host "Paste the receiver's https://...workers.dev address shown above"
}

# 5. Token
Step "Creating the access token"
$token = $null
if ($KeepToken -and $OutFile -and (Test-Path -LiteralPath $OutFile)) {
    $token = (Get-Content -LiteralPath $OutFile -Raw | ConvertFrom-Json).token
}
if (-not $token) {
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $token = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}
$token | & npx.cmd --yes $wrangler secret put API_TOKEN
if ($LASTEXITCODE -ne 0) { Fail "Could not save the token in Cloudflare." }

# 6. Hand over to MailArch
$result = [ordered]@{ url = $url.TrimEnd('/'); token = $token; created = (Get-Date).ToString("o") } | ConvertTo-Json
if ($OutFile) {
    $dir = Split-Path -Parent $OutFile
    if ($dir) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    Set-Content -LiteralPath $OutFile -Value $result -Encoding UTF8
    Write-Host "MailArch has the receiver's address and token." -ForegroundColor Green
} else {
    Write-Host ""
    Write-Host "Receiver address: $url" -ForegroundColor Green
    Write-Host "Token:            $token" -ForegroundColor Green
    Write-Host "Enter both in MailArch: Add account > Cloudflare forward receiver."
}

# 7. Email Routing (done in the dashboard)
Step "Last step: send your domain's mail to the receiver"
Write-Host @"
In the Cloudflare page that opens:
  1. Pick your domain, then Email > Email Routing. If it is off, click Get started / Enable
     and let Cloudflare add the DNS records it suggests.
  2. Open Routing rules. Under Catch-all address click Edit:
       Action: Send to a Worker    Destination: mailarch-receiver    then Save, and turn it on.
Every address at your domain then arrives in MailArch, filed by address
(for example gmail@yourdomain.com and outlook@yourdomain.com).
"@
Start-Process "https://dash.cloudflare.com/?to=/:account/:zone/email/routing/routes"
Read-Host "Press Enter to close this window"
