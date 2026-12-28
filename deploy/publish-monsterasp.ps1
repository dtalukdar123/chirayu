<#
  Sanjeevani HMIS - publish the demo to MonsterASP.NET (https://chirayudemo.runasp.net).
  Run it with Deploy-MonsterASP.bat in the project folder (no Administrator rights needed).

  What it does
    1. dotnet publish the API (Release), with the front-end and the database scripts inside it
    2. adds the server's settings file (appsettings.Production.json), which lives only on this PC in
         %USERPROFILE%\.chirayu\monsterasp\
       The first run asks for the database connection string and the first password of the 'admin' user,
       and makes new random keys. Nothing secret is written into the project folder or the repository.
    3. uploads everything to the website with Web Deploy, using the publish profile (.publishSettings, downloaded from
       the Control Panel > Deploy) if it is in %USERPROFILE%\.chirayu\monsterasp\, else asking for the password.
       Without Web Deploy on this PC it makes a ZIP instead, to upload in the Control Panel.

  On the server the app then creates or updates the database tables by itself (Database:ApplyScripts):
  watch https://chirayudemo.runasp.net/api/health until "database" says "up to date". The first time takes a few minutes.

  Options
    -ZipOnly        only make the ZIP, do not upload
    -NewSettings    ask for the connection string and admin password again (makes a new settings file;
                    the old one is kept as appsettings.Production.json.bak)
#>
[CmdletBinding()]
param(
    [switch]$ZipOnly,
    [switch]$NewSettings,
    [string]$SiteUrl = 'https://chirayudemo.runasp.net'
)
$ErrorActionPreference = 'Stop'
$here = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Definition }
$root = Split-Path -Parent $here

$api      = Join-Path $root 'api\Hmis.Api\Hmis.Api.csproj'
$frontend = Join-Path $root 'frontend'
$database = Join-Path $root 'database'
if (-not (Test-Path $api)) { throw "Cannot find $api." }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw "The .NET SDK (dotnet) is not installed on this PC." }

# Secrets stay in the user's profile, outside the project.
$secretDir = Join-Path $env:USERPROFILE '.chirayu\monsterasp'
New-Item -ItemType Directory -Force -Path $secretDir | Out-Null
$settings = Join-Path $secretDir 'appsettings.Production.json'
$siteFile = Join-Path $secretDir 'site.json'

function Plain([Security.SecureString]$s) {
    $p = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($s)
    try { [Runtime.InteropServices.Marshal]::PtrToStringBSTR($p) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($p) }
}
function NewKey { $b = New-Object byte[] 48; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b) }

# ------------------------------------------------------------------ settings (first run)
if ($NewSettings -and (Test-Path $settings)) { Copy-Item $settings "$settings.bak" -Force; Remove-Item $settings -Force }
if (-not (Test-Path $settings)) {
    Write-Host ""
    Write-Host "First run: the server's settings file." -ForegroundColor Cyan
    Write-Host "  MonsterASP Control Panel > Databases > your database > Local access > CONNECTION STRING > 'Show with password' > copy."
    Write-Host "  Paste it here (it is not shown while you paste; right-click pastes in this window)."
    do {
        $cs = (Plain (Read-Host -AsSecureString "Connection string")).Trim()
        $ok = $cs -match '(?i)(^|;)\s*Server\s*=' -and $cs -match '(?i)(^|;)\s*Database\s*=' -and $cs -match '(?i)(^|;)\s*Password\s*=\s*[^;*]'
        if (-not $ok) { Write-Host "  That does not look like the full connection string with the password (Server=...; Database=...; User Id=...; Password=...;). Try again." -ForegroundColor Yellow }
    } until ($ok)
    if ($cs -notmatch '(?i)Application Name\s*=') { $cs = $cs.TrimEnd(';', ' ') + '; Application Name=Sanjeevani' }

    Write-Host ""
    Write-Host "  First password for the user 'admin' (at least 8 characters). The app asks to change it at the first sign-in."
    do {
        $p1 = Plain (Read-Host -AsSecureString "Admin password")
        $p2 = Plain (Read-Host -AsSecureString "Same again")
        $ok = $p1.Length -ge 8 -and $p1 -ceq $p2
        if (-not $ok) { Write-Host "  The two did not match or are shorter than 8 characters. Try again." -ForegroundColor Yellow }
    } until ($ok)

    $obj = [ordered]@{
        ConnectionStrings = [ordered]@{ Hmis = $cs }
        Jwt               = [ordered]@{ Key = (NewKey) }
        Security          = [ordered]@{ IdHashKey = (NewKey) }
        Bootstrap         = [ordered]@{ AdminPassword = $p1 }
        Frontend          = [ordered]@{ Path = 'frontend' }
        Database          = [ordered]@{ ApplyScripts = $true; ScriptsPath = 'database' }
        Hosting           = [ordered]@{ BackgroundJobs = $true }
        Demo              = [ordered]@{ Notice = 'DEMO server - test data only. Do not enter real patient details.' }
        Abdm              = [ordered]@{ Mode = 'Simulator' }
        Logging           = [ordered]@{ LogLevel = [ordered]@{ Default = 'Information'; 'Microsoft.AspNetCore' = 'Warning' } }
    }
    $obj | ConvertTo-Json -Depth 5 | Set-Content $settings -Encoding UTF8
    $cs = $null; $p1 = $null; $p2 = $null
    Write-Host "  Saved in $settings (only on this PC)." -ForegroundColor Green
} else {
    Write-Host "Using the settings in $settings  (run with -NewSettings to enter them again)."
}

# ------------------------------------------------------------------ build
$stamp = Get-Date -Format 'yyyyMMdd-HHmm'
$work  = Join-Path $here "releases\monsterasp-$stamp"
$site  = Join-Path $work 'site'
New-Item -ItemType Directory -Force -Path $site | Out-Null

Write-Host ""
Write-Host "1/4  Publishing the API (Release)..." -ForegroundColor Cyan
& dotnet publish $api -c Release -o $site --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed. Fix the build errors shown above, then run again." }
Get-ChildItem $site -Filter 'appsettings.Development.json' -ErrorAction SilentlyContinue | Remove-Item -Force

Write-Host "2/4  Adding the front-end and the database scripts..." -ForegroundColor Cyan
$feOut = Join-Path $site 'frontend'
Copy-Item $frontend $feOut -Recurse -Force
$cfgJs = Join-Path $feOut 'assets\config.js'
if (Test-Path $cfgJs) {
    $txt = Get-Content $cfgJs -Raw
    $txt = [regex]::Replace($txt, "apiBase:\s*'[^']*'", "apiBase: 'same-origin'")
    Set-Content -Path $cfgJs -Value $txt -Encoding UTF8
}
$dbOut = Join-Path $site 'database'
New-Item -ItemType Directory -Force -Path $dbOut | Out-Null
Get-ChildItem $database -Filter '*.sql' | Where-Object { $_.Name -match '^\d{3}_' -and $_.Name -notlike '000_*' } | Copy-Item -Destination $dbOut

Write-Host "3/4  Adding the server settings..." -ForegroundColor Cyan
Copy-Item $settings (Join-Path $site 'appsettings.Production.json') -Force

# ------------------------------------------------------------------ upload
$msdeploy = @("${env:ProgramFiles}\IIS\Microsoft Web Deploy V3\msdeploy.exe", "${env:ProgramFiles(x86)}\IIS\Microsoft Web Deploy V3\msdeploy.exe") |
    Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

function MakeZip {
    $zip = Join-Path $here "releases\monsterasp-$stamp.zip"
    Compress-Archive -Path (Join-Path $site '*') -DestinationPath $zip -Force
    Write-Host ""
    Write-Host "ZIP ready: $zip" -ForegroundColor Green
    Write-Host "Upload it in the MonsterASP Control Panel: Websites > chirayudemo > Deploy > upload ZIP (content goes into wwwroot)."
    Write-Host "It contains the server settings with the database password: delete the ZIP after uploading, and do not share it."
}

try {
    if ($ZipOnly -or -not $msdeploy) {
        if (-not $ZipOnly) { Write-Host "Web Deploy is not installed on this PC, so a ZIP is made instead (install 'Web Deploy 4' from Microsoft to upload directly next time)." -ForegroundColor Yellow }
        Write-Host "4/4  Making the ZIP..." -ForegroundColor Cyan
        MakeZip
    } else {
        Write-Host "4/4  Uploading with Web Deploy..." -ForegroundColor Cyan
        # The publish profile downloaded from the Control Panel (Deploy > Web Deploy), kept in the settings folder.
        $profileFile = Get-ChildItem $secretDir -Filter '*.publishSettings' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($profileFile) {
            $pp = ([xml](Get-Content $profileFile.FullName -Raw)).publishData.publishProfile | Where-Object { $_.publishMethod -eq 'MSDeploy' } | Select-Object -First 1
            if (-not $pp) { throw "$($profileFile.FullName) has no Web Deploy (MSDeploy) profile." }
            $siteId = $pp.msdeploySite; $user = $pp.userName; $pw = $pp.userPWD
            $hostName = ($pp.publishUrl -replace '^https?://', '' -replace '[:/].*$', '')
            Write-Host "  Using the publish profile $($profileFile.Name) (site $siteId)."
        } else {
            $siteId = $null
            if (Test-Path $siteFile) { try { $siteId = (Get-Content $siteFile -Raw | ConvertFrom-Json).SiteId } catch { } }
            if (-not $siteId) {
                Write-Host "  Control Panel > Websites > chirayudemo > Deploy > Web Deploy card: the Site (e.g. site12345)."
                Write-Host "  (Or download the publish profile there and put the .publishSettings file in $secretDir.)"
                do { $siteId = (Read-Host "Site").Trim() } until ($siteId -match '^[A-Za-z0-9_-]+$')
                @{ SiteId = $siteId } | ConvertTo-Json | Set-Content $siteFile -Encoding UTF8
            }
            Write-Host "  Site: $siteId   (to change it, delete $siteFile)"
            $user = $siteId; $hostName = "$siteId.siteasp.net"
            $pw = Plain (Read-Host -AsSecureString "Web Deploy password (same card; not saved)")
        }
        $url = "https://${hostName}:8172/msdeploy.axd?site=$siteId"
        $msArgs = @(
            '-verb:sync',
            "-source:contentPath=`"$site`"",
            "-dest:contentPath=`"$siteId`",computerName=`"$url`",userName=`"$user`",password=`"$pw`",authType=`"Basic`",includeAcls=`"False`"",
            # DoNotDeleteRule: leave files already on the server (e.g. MonsterASP's sample app, which the
            # Web Deploy user may not delete); ours are overwritten.
            '-allowUntrusted', '-enableRule:AppOffline', '-enableRule:DoNotDeleteRule', '-retryAttempts:5', '-retryInterval:3000',
            '-disableLink:AppPoolExtension', '-disableLink:ContentExtension', '-disableLink:CertificateExtension'
        )
        $p = Start-Process -FilePath $msdeploy -ArgumentList $msArgs -NoNewWindow -Wait -PassThru
        $pw = $null; $msArgs = $null
        if ($p.ExitCode -ne 0) {
            Write-Host "Web Deploy failed (exit code $($p.ExitCode)). Check the Site and password, or run with -ZipOnly and upload the ZIP." -ForegroundColor Red
            exit 1
        }
        Write-Host ""
        Write-Host "Uploaded to $SiteUrl" -ForegroundColor Green
    }
} finally {
    # The settings copy inside the build folder holds the password: remove it.
    Remove-Item (Join-Path $site 'appsettings.Production.json') -Force -ErrorAction SilentlyContinue
}

Write-Host ""
Write-Host "Next:"
Write-Host "  1. Open $SiteUrl/api/health  - 'database' shows the set-up progress; wait for 'up to date' (first time: a few minutes)."
Write-Host "  2. Open $SiteUrl and sign in as admin with the password you chose; you will be asked to change it."
