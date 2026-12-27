<#
.SYNOPSIS
  One-click launcher: pulls latest GitHub-recorded paper trading DB,
  syncs it safely into IIS (mirror mode, auto-engine disabled), and opens https://sharemarket.local
#>
param([switch]$SkipBrowser)

$ErrorActionPreference = "Stop"

$RepoDir    = "E:\ShareMarketApp"
$SourceDb   = Join-Path $RepoDir "Data\sharemarket.db"
$PublishDir = "C:\inetpub\ShareMarketApp"
$DataDir    = Join-Path $PublishDir "Data"
$TargetDb   = Join-Path $DataDir "sharemarket.db"
$PoolName   = "ShareMarketAppPool"
$SiteName   = "ShareMarketApp"
$Url        = "https://sharemarket.local"
$AppCmd     = "$env:SystemRoot\System32\inetsrv\appcmd.exe"

# Self-elevate for IIS app pool control, then open browser in normal user session
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $proc = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -SkipBrowser"
    if ($proc.ExitCode -eq 0 -and -not $SkipBrowser) {
        Start-Process $Url
    }
    exit $proc.ExitCode
}

Write-Host "==============================================================" -ForegroundColor Cyan
Write-Host "  ShareMarketApp - Syncing Latest GitHub Data to IIS" -ForegroundColor Cyan
Write-Host "==============================================================" -ForegroundColor Cyan

# 1. Verify IIS site exists
if (-not (Test-Path $AppCmd) -or -not (Test-Path $PublishDir)) {
    Write-Host "ERROR: IIS site not installed yet. Run setup_iis.ps1 first!" -ForegroundColor Red
    Read-Host "Press Enter to exit"
    exit 1
}

# 2. Pull latest data from GitHub (fast-forward only so local edits are never overwritten)
Write-Host "[1/4] Pulling latest GitHub data (git pull --ff-only)..." -ForegroundColor Cyan
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
$pullOut = git -C $RepoDir pull --ff-only 2>&1
$pullCode = $LASTEXITCODE
$ErrorActionPreference = $prevEap

if ($pullCode -eq 0) {
    Write-Host ($pullOut -join "`n") -ForegroundColor Green
} else {
    Write-Host "WARNING: git pull did not complete cleanly. Continuing with existing local DB copy." -ForegroundColor Yellow
    Write-Host ($pullOut -join "`n") -ForegroundColor Gray
}

# 3. Safely replace IIS SQLite DB (stop pool -> clear WAL/SHM -> copy -> start pool)
Write-Host "[2/4] Updating IIS database from $SourceDb..." -ForegroundColor Cyan
if (-not (Test-Path $SourceDb)) {
    Write-Host "ERROR: Source database not found at $SourceDb" -ForegroundColor Red
    Read-Host "Press Enter to exit"
    exit 1
}

& $AppCmd stop site /site.name:"$SiteName" 2>$null | Out-Null
& $AppCmd stop apppool /apppool.name:"$PoolName" 2>$null | Out-Null
Start-Sleep -Seconds 2

if (-not (Test-Path $DataDir)) {
    New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
}

Remove-Item (Join-Path $DataDir "sharemarket.db-wal"), (Join-Path $DataDir "sharemarket.db-shm") -Force -ErrorAction SilentlyContinue
Copy-Item $SourceDb $TargetDb -Force
icacls $DataDir /grant "IIS AppPool\${PoolName}:(OI)(CI)M" /T /Q | Out-Null

# 4. Restart IIS & verify
Write-Host "[3/4] Starting IIS site ($Url)..." -ForegroundColor Cyan
& $AppCmd start apppool /apppool.name:"$PoolName" 2>$null | Out-Null
& $AppCmd start site /site.name:"$SiteName" 2>$null | Out-Null

$ready = $false
for ($i = 0; $i -lt 8; $i++) {
    Start-Sleep -Seconds 1
    try {
        $status = Invoke-RestMethod -Uri "$Url/api/status" -TimeoutSec 5
        $ready = $true
        Write-Host "[4/4] LIVE! GitHub mirror synced and running at $Url" -ForegroundColor Green
        Write-Host "      Today trades: $($status.todayClosedTrades) closed / $($status.todayOpenTrades) open / $($status.todayPendingTrades) pending | Auto-Engine: $($status.isRunning)" -ForegroundColor Gray
        break
    } catch {
        # keep retrying until site warms up
    }
}

if (-not $ready) {
    Write-Host "[4/4] IIS started (warmup taking a few extra seconds). Opening $Url..." -ForegroundColor Yellow
}

if (-not $SkipBrowser) {
    Start-Process $Url
}

Start-Sleep -Seconds 2
