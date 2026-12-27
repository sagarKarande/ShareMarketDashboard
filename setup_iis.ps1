<#
.SYNOPSIS
  Hosts ShareMarketApp in local Windows IIS at https://sharemarket.local (and http://sharemarket.local)
.NOTES
  Run this script in PowerShell (Run as Administrator).
  Requires Microsoft .NET 9.0 ASP.NET Core Hosting Bundle (Windows x64).
#>

$ErrorActionPreference = "Stop"

$SiteName     = "ShareMarketApp"
$PoolName     = "ShareMarketAppPool"
$HostName     = "sharemarket.local"
$SourceProj   = "E:\ShareMarketApp\ShareMarketApp.csproj"
$PublishDir   = "C:\inetpub\ShareMarketApp"
$DataDir      = Join-Path $PublishDir "Data"
$HostsFile    = "$env:SystemRoot\System32\drivers\etc\hosts"

# 1. Require Administrator
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "ERROR: Please right-click PowerShell -> 'Run as administrator', then re-run:" -ForegroundColor Red
    Write-Host "  powershell -ExecutionPolicy Bypass -File E:\ShareMarketApp\setup_iis.ps1" -ForegroundColor Yellow
    exit 1
}

$AppCmd = "$env:SystemRoot\System32\inetsrv\appcmd.exe"

# 2. Enable IIS if not installed
Write-Host "[1/7] Checking IIS..." -ForegroundColor Cyan
if (-not (Test-Path $AppCmd)) {
    Write-Host "Enabling IIS features (takes ~1 minute)..." -ForegroundColor Yellow
    Enable-WindowsOptionalFeature -Online -NoRestart -FeatureName @(
        "IIS-WebServerRole",
        "IIS-WebServer",
        "IIS-CommonHttpFeatures",
        "IIS-DefaultDocument",
        "IIS-StaticContent",
        "IIS-HealthAndDiagnostics",
        "IIS-HttpLogging",
        "IIS-Security",
        "IIS-RequestFiltering",
        "IIS-WebSockets",
        "IIS-ManagementConsole",
        "IIS-ManagementScriptingTools"
    ) | Out-Null
}
if (-not (Test-Path $AppCmd)) {
    throw "IIS appcmd.exe not found at $AppCmd. Please restart Windows after enabling IIS and re-run."
}

# 3. Check ASP.NET Core Hosting Bundle (AspNetCoreModuleV2)
Write-Host "[2/7] Checking ASP.NET Core 9 Hosting Bundle..." -ForegroundColor Cyan
$ancmPath = "C:\Program Files\IIS\Asp.Net Core Module\V2\aspnetcorev2.dll"
if (-not (Test-Path $ancmPath)) {
    Write-Host ""
    Write-Host "MISSING: ASP.NET Core 9.0 Hosting Bundle (required for IIS to run .NET 9)." -ForegroundColor Red
    Write-Host "Download & install the 'Hosting Bundle' from:" -ForegroundColor Yellow
    Write-Host "  https://dotnet.microsoft.com/en-us/download/dotnet/9.0" -ForegroundColor White
    Write-Host "After installing, run this script again!" -ForegroundColor Yellow
    exit 2
}

# 4. Publish ShareMarketApp (preserve existing IIS Data\sharemarket.db if present)
Write-Host "[3/7] Publishing Release build to $PublishDir..." -ForegroundColor Cyan
$backupDb = $null
$existingDb = Join-Path $DataDir "sharemarket.db"
if (Test-Path $existingDb) {
    $backupDb = Join-Path $env:TEMP "sharemarket_iis_backup.db"
    Copy-Item $existingDb $backupDb -Force
}

& $AppCmd stop site /site.name:"$SiteName" 2>$null | Out-Null
& $AppCmd stop apppool /apppool.name:"$PoolName" 2>$null | Out-Null
Start-Sleep -Seconds 2

dotnet publish $SourceProj -c Release -o $PublishDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

if (-not (Test-Path $DataDir)) {
    New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
}

# Restore existing IIS DB, or seed from E:\ShareMarketApp\Data\sharemarket.db on first deploy
if ($backupDb -and (Test-Path $backupDb)) {
    Copy-Item $backupDb $existingDb -Force
    Remove-Item $backupDb -Force -ErrorAction SilentlyContinue
} elseif ((Test-Path "E:\ShareMarketApp\Data\sharemarket.db") -and (-not (Test-Path $existingDb))) {
    Copy-Item "E:\ShareMarketApp\Data\sharemarket.db" $existingDb -Force
    Write-Host "Copied existing database to $existingDb" -ForegroundColor Green
}

# Ensure web.config points SQLite to Data/sharemarket.db in production
$webConfig = Join-Path $PublishDir "web.config"
if (Test-Path $webConfig) {
    [xml]$xml = Get-Content $webConfig
    $aspNet = $xml.SelectSingleNode("//configuration/location/system.webServer/aspNetCore")
    if (-not $aspNet) {
        $aspNet = $xml.SelectSingleNode("//configuration/system.webServer/aspNetCore")
    }
    if ($aspNet) {
        $envNode = $aspNet.SelectSingleNode("environmentVariables")
        if (-not $envNode) {
            $envNode = $xml.CreateElement("environmentVariables")
            $aspNet.AppendChild($envNode) | Out-Null
        }
        $envSettings = @{
            "DatabasePath"      = "Data/sharemarket.db"
            "DisableAutoEngine" = "true"
        }
        foreach ($key in $envSettings.Keys) {
            $existingEnv = $envNode.SelectSingleNode("environmentVariable[@name='$key']")
            if (-not $existingEnv) {
                $var = $xml.CreateElement("environmentVariable")
                $var.SetAttribute("name", $key)
                $var.SetAttribute("value", $envSettings[$key])
                $envNode.AppendChild($var) | Out-Null
            } else {
                $existingEnv.SetAttribute("value", $envSettings[$key])
            }
        }
        $xml.Save($webConfig)
    }
}

# 5. Create & trust local self-signed SSL certificate for HTTPS
Write-Host "[4/7] Configuring trusted local SSL certificate for $HostName..." -ForegroundColor Cyan
$cert = Get-ChildItem -Path Cert:\LocalMachine\My |
    Where-Object { $_.FriendlyName -eq "ShareMarketApp Local SSL" -and $_.NotAfter -gt (Get-Date).AddDays(30) } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if (-not $cert) {
    $cert = New-SelfSignedCertificate `
        -DnsName $HostName `
        -CertStoreLocation "Cert:\LocalMachine\My" `
        -FriendlyName "ShareMarketApp Local SSL" `
        -KeyAlgorithm RSA `
        -KeyLength 2048 `
        -HashAlgorithm SHA256 `
        -NotAfter (Get-Date).AddYears(5) `
        -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.1")
    Write-Host "Created SSL certificate for $HostName ($($cert.Thumbprint))." -ForegroundColor Green
} else {
    Write-Host "Reusing existing SSL certificate ($($cert.Thumbprint))." -ForegroundColor Gray
}

$trusted = Get-ChildItem -Path Cert:\LocalMachine\Root | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
if (-not $trusted) {
    $rootStore = New-Object System.Security.Cryptography.X509Certificates.X509Store("Root", "LocalMachine")
    $rootStore.Open("ReadWrite")
    $rootStore.Add($cert)
    $rootStore.Close()
    Write-Host "Trusted certificate in Local Computer Root store (no browser warnings)." -ForegroundColor Green
} else {
    Write-Host "Certificate is already trusted." -ForegroundColor Gray
}

# 6. Configure App Pool & Website via appcmd.exe (works in any PowerShell)
Write-Host "[5/7] Configuring IIS App Pool & Site ($HostName HTTP + HTTPS)..." -ForegroundColor Cyan
$poolExists = & $AppCmd list apppool /name:"$PoolName" 2>$null
if (-not $poolExists) {
    & $AppCmd add apppool /name:"$PoolName" | Out-Null
}
& $AppCmd set apppool /apppool.name:"$PoolName" /managedRuntimeVersion:"" /startMode:AlwaysRunning /processModel.idleTimeout:00:00:00 | Out-Null

$siteExists = & $AppCmd list site /name:"$SiteName" 2>$null
if ($siteExists) {
    & $AppCmd delete site /site.name:"$SiteName" | Out-Null
}
& $AppCmd add site /name:"$SiteName" /bindings:"http/*:80:$HostName" /physicalPath:"$PublishDir" | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "appcmd add site failed with exit code $LASTEXITCODE"
}
& $AppCmd set site /site.name:"$SiteName" "/+bindings.[protocol='https',bindingInformation='*:443:$HostName',sslFlags='1']" | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "appcmd add https binding failed with exit code $LASTEXITCODE"
}
& $AppCmd set app "$SiteName/" /applicationPool:"$PoolName" /preloadEnabled:true | Out-Null

# Bind certificate to hostnameport (SNI) via netsh
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
netsh http delete sslcert hostnameport="${HostName}:443" 2>$null | Out-Null
$ErrorActionPreference = $prevEap
$iisAppId = "{4dc3e181-e14b-4a21-b022-59fc669b0914}"
netsh http add sslcert hostnameport="${HostName}:443" certhash="$($cert.Thumbprint)" appid="$iisAppId" certstorename=MY | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "netsh http add sslcert failed with exit code $LASTEXITCODE"
}

# Grant IIS App Pool Modify permission on Data\ for SQLite WAL mode
Write-Host "[6/7] Setting SQLite folder permissions..." -ForegroundColor Cyan
icacls $DataDir /grant "IIS AppPool\${PoolName}:(OI)(CI)M" /T /Q | Out-Null

# 7. Add hosts entry & start site
Write-Host "[7/7] Updating hosts file & starting site..." -ForegroundColor Cyan
$hostsContent = Get-Content $HostsFile -Raw
if ($hostsContent -notmatch "(?m)^\s*127\.0\.0\.1\s+$([regex]::Escape($HostName))\b") {
    Add-Content -Path $HostsFile -Value "`r`n127.0.0.1`t$HostName"
    Write-Host "Added 127.0.0.1 $HostName to hosts file." -ForegroundColor Green
} else {
    Write-Host "hosts entry for $HostName already exists." -ForegroundColor Gray
}

& $AppCmd start apppool /apppool.name:"$PoolName" 2>$null | Out-Null
& $AppCmd start site /site.name:"$SiteName" 2>$null | Out-Null
Start-Sleep -Seconds 3

try {
    $status = Invoke-RestMethod -Uri "https://$HostName/api/status" -TimeoutSec 10
    Write-Host ""
    Write-Host "SUCCESS! ShareMarketApp is LIVE on IIS with trusted HTTPS:" -ForegroundColor Green
    Write-Host "  https://$HostName" -ForegroundColor White
    Write-Host "  http://$HostName" -ForegroundColor Gray
    Write-Host "  Provider: $($status.activeProvider) | Universe: $($status.universeMode)" -ForegroundColor Gray
    Write-Host ""
    Write-Host "Note: Do not run run_app.bat at the same time (IIS now owns the live desktop app)." -ForegroundColor Yellow
} catch {
    Write-Host ""
    Write-Host "Site created & started! Check https://$HostName in your browser." -ForegroundColor Yellow
    Write-Host "Verify error: $($_.Exception.Message)" -ForegroundColor Gray
    Write-Host "If it shows 500/502, check Event Viewer -> Windows Logs -> Application." -ForegroundColor Gray
}
