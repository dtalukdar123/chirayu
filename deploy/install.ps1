<#
  HMIS - install or update the application on an internal Windows server (IIS + SQL Server).
  Run as Administrator, from inside an unzipped release folder (made by deploy\publish.ps1):

    powershell -ExecutionPolicy Bypass -File .\install.ps1
    powershell -ExecutionPolicy Bypass -File .\install.ps1 -Port 8080 -SqlServer ".\SQLEXPRESS"

  First run: sets up IIS (app pool + site), the firewall, the settings file and the database login.
  Every run:  takes the site offline for a moment, backs up the current version and the database,
              runs any new database scripts, copies the new version in and brings the site back.

  Parameters
    -SiteName     IIS site and app pool name                       (default HMIS)
    -Port         HTTP port users open        (default: the site's current port; 80 for a new site)
    -InstallRoot  where the app, settings, backups and logs live    (default C:\HMIS)
    -SqlServer    SQL Server instance, e.g. .\SQLEXPRESS            (default: from the settings, else from Visual Studio's
                  connection string on this PC, else the SQL Server installed here)
    -Database     database name                                     (default CHIRAYU)
    -BaselineUpTo mark scripts up to this number as already applied without running them
                  (use once, e.g. -BaselineUpTo 14, on a database you have kept up to date by hand)
    -SkipDatabase do not touch the database (no backup, no scripts)
    -SkipDbBackup do not back up the database before running scripts

  Secure address (https). Browsers open the camera (patient photo) only on https, so use one of these:
    -CertThumbprint  a certificate from your IT team, already in the server's "Local Computer > Personal" store
    -SelfSignedCert  make (once) a certificate for this server's name and IP addresses, valid 3 years;
                     the public part is saved as C:\HMIS\config\HMIS-certificate.cer for IT to install on every PC
    -HttpsPort       https port (default: the current one; 443 the first time)
    -HostNames       extra names / IP addresses to put in a self-signed certificate, e.g. hmis.jecrc.local,172.16.126.10
    -NewCertificate  make a fresh self-signed certificate even if one exists (then install the new .cer on the PCs)
  With https on, plain http addresses forward to https (except on the server itself).
#>
[CmdletBinding()]
param(
    [string]$SiteName = 'HMIS',
    [int]$Port = 0,
    [string]$InstallRoot = 'C:\HMIS',
    [string]$SqlServer = '',
    [string]$Database = 'CHIRAYU',
    [int]$BaselineUpTo = -1,
    [switch]$SkipDatabase,
    [switch]$SkipDbBackup,
    [string]$CertThumbprint = '',
    [switch]$SelfSignedCert,
    [int]$HttpsPort = 0,
    [string[]]$HostNames = @(),
    [switch]$NewCertificate
)
$ErrorActionPreference = 'Stop'
$release = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Definition }
$newApp  = Join-Path $release 'app'
$newDb   = Join-Path $release 'database'
$stamp   = Get-Date -Format 'yyyyMMdd-HHmmss'

function Step($text) { Write-Host ""; Write-Host "== $text" -ForegroundColor Cyan }
function Info($text) { Write-Host "   $text" }
function Warn($text) { Write-Host "   $text" -ForegroundColor Yellow }

# ------------------------------------------------------------------ checks
$me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw "Run this in PowerShell opened with 'Run as administrator'." }
if (-not (Test-Path (Join-Path $newApp 'Hmis.Api.dll'))) { throw "This folder is not a release (app\Hmis.Api.dll missing). Unzip the release made by publish.ps1 and run install.ps1 from inside it." }

Step "Checking IIS"
$isServer = [bool](Get-Command Install-WindowsFeature -ErrorAction SilentlyContinue)
if ($isServer) {
    $need = 'Web-Server', 'Web-Static-Content', 'Web-Default-Doc', 'Web-Http-Errors', 'Web-Http-Logging', 'Web-Stat-Compression', 'Web-Filtering', 'Web-Mgmt-Console', 'Web-WebSockets'
    $missing = $need | Where-Object { -not (Get-WindowsFeature $_).Installed }
    if ($missing) { Info "Installing: $($missing -join ', ')"; Install-WindowsFeature $missing | Out-Null }
} else {
    $need = 'IIS-WebServerRole', 'IIS-WebServer', 'IIS-CommonHttpFeatures', 'IIS-StaticContent', 'IIS-DefaultDocument', 'IIS-HttpErrors', 'IIS-HttpLogging', 'IIS-RequestFiltering', 'IIS-HttpCompressionStatic', 'IIS-ManagementConsole', 'IIS-WebSockets'
    $missing = $need | Where-Object { (Get-WindowsOptionalFeature -Online -FeatureName $_).State -ne 'Enabled' }
    if ($missing) { Info "Turning on: $($missing -join ', ')"; Enable-WindowsOptionalFeature -Online -FeatureName $missing -All -NoRestart | Out-Null }
}
Info "IIS is ready."

$ancm = Join-Path $env:ProgramFiles 'IIS\Asp.Net Core Module\V2\aspnetcorev2.dll'
if (-not (Test-Path $ancm)) {
    throw @"
The ASP.NET Core Hosting Bundle is not installed, so IIS cannot run the API.
  1. Download 'Hosting Bundle' for .NET 10 from https://dotnet.microsoft.com/download/dotnet/10.0
     (Runtime section, Windows, 'Hosting Bundle').
  2. Install it, then run 'iisreset' (or restart the server).
  3. Run this script again.
"@
}
Info "ASP.NET Core Hosting Bundle found."
Import-Module WebAdministration

# ------------------------------------------------------------------ folders and settings
Step "Folders and settings"
$appDir = Join-Path $InstallRoot 'app'
$cfgDir = Join-Path $InstallRoot 'config'
$bakDir = Join-Path $InstallRoot 'backups'
$logDir = Join-Path $InstallRoot 'logs'
$appDir, $cfgDir, $bakDir, $logDir | ForEach-Object { New-Item -ItemType Directory -Force -Path $_ | Out-Null }

$settings = Join-Path $cfgDir 'appsettings.Production.json'
$secrets  = Join-Path $env:APPDATA 'Microsoft\UserSecrets\hmis-api-7c1f2e1a\secrets.json'

# ------------------------------------------------------------------ which SQL Server
function CsPart([string]$cs, [string[]]$keys) {
    if (-not $cs) { return $null }
    foreach ($part in ($cs -split ';')) {
        $kv = $part -split '=', 2
        if ($kv.Count -eq 2 -and ($keys -contains $kv[0].Trim()) -and $kv[1].Trim()) { return $kv[1].Trim() }
    }
    return $null
}
function SecretConn {
    if (-not (Test-Path $secrets)) { return $null }
    try { $s = Get-Content $secrets -Raw | ConvertFrom-Json } catch { return $null }
    $cs = $s.'ConnectionStrings:Hmis'; if (-not $cs -and $s.ConnectionStrings) { $cs = $s.ConnectionStrings.Hmis }
    return $cs
}
$settingsConn = $null
if (Test-Path $settings) { try { $settingsConn = (Get-Content $settings -Raw | ConvertFrom-Json).ConnectionStrings.Hmis } catch { } }
$localInstances = @(Get-Service -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq 'MSSQLSERVER' -or $_.Name -like 'MSSQL$*' } |
    ForEach-Object { if ($_.Name -eq 'MSSQLSERVER') { 'localhost' } else { '.\' + $_.Name.Substring(6) } })
if (-not $PSBoundParameters.ContainsKey('Database')) {
    $d = CsPart $settingsConn @('Database', 'Initial Catalog'); if (-not $d) { $d = CsPart (SecretConn) @('Database', 'Initial Catalog') }
    if ($d) { $Database = $d }
}
# Where to look: what you gave, else the settings file, Visual Studio's connection string, each SQL Server on this PC, localhost.
$candidates = @()
if ($SqlServer) { $candidates = @(@{ Name = $SqlServer; From = 'you (-SqlServer)' }) }
else {
    $x = CsPart $settingsConn @('Server', 'Data Source', 'Address', 'Addr'); if ($x) { $candidates += @{ Name = $x; From = 'the settings file' } }
    $x = CsPart (SecretConn) @('Server', 'Data Source', 'Address', 'Addr'); if ($x) { $candidates += @{ Name = $x; From = "Visual Studio's connection string" } }
    foreach ($i in $localInstances) { $candidates += @{ Name = $i; From = 'the SQL Server installed here' } }
    $candidates += @{ Name = 'localhost'; From = 'the default' }
    $seen = @{}; $candidates = @($candidates | Where-Object { $k = $_.Name.ToLower(); if ($seen[$k]) { $false } else { $seen[$k] = $true; $true } })
}
if ($SkipDatabase) { $SqlServer = $candidates[0].Name; Info "SQL Server: $SqlServer (not checked: -SkipDatabase)." }
else {
    if (-not (Get-Command sqlcmd -ErrorAction SilentlyContinue)) { throw "sqlcmd was not found. Install 'sqlcmd' (Microsoft ODBC + Command Line Utilities for SQL Server) or run with -SkipDatabase and apply the scripts in SSMS." }
    $SqlServer = $null; $tried = @()
    foreach ($c in $candidates) {
        $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        $probe = & sqlcmd -S $c.Name -d master -E -b -l 10 -h -1 -W -Q "SET NOCOUNT ON; SELECT 1" 2>&1
        $probeCode = $LASTEXITCODE; $ErrorActionPreference = $eap
        if ($probeCode -eq 0) { $SqlServer = $c.Name; Info "SQL Server: $SqlServer, database $Database (from $($c.From))."; break }
        $tried += "    $($c.Name) (from $($c.From)): $((($probe | Out-String).Trim() -split "`n")[0])"
    }
    if (-not $SqlServer) {
        $found = if ($localInstances) { "SQL Server on this PC: $($localInstances -join ', ')." } else { 'No SQL Server service was found on this PC.' }
        throw @"
Cannot connect to SQL Server with your Windows login. Tried:
$($tried -join "`n")
  $found
  Run again with the server name you type in SSMS > Connect, e.g.:
    powershell -ExecutionPolicy Bypass -File .\install.ps1 -SqlServer ".\SQLEXPRESS"
  Also check that the SQL Server service is running (services.msc).
"@
    }
}

if (-not (Test-Path $settings)) {
    Info "First install: creating $settings"
    function NewKey { $b = New-Object byte[] 48; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b) }
    # The ID hash key must be the same one the development database used, or duplicate checks on Aadhaar / ID numbers stop matching.
    $idKey = $null
    if (Test-Path $secrets) {
        try { $s = Get-Content $secrets -Raw | ConvertFrom-Json; $idKey = $s.'Security:IdHashKey'; if (-not $idKey) { $idKey = $s.Security.IdHashKey } } catch { }
        if ($idKey) { Info "Using the ID hash key from this PC's development secrets." }
    }
    if (-not $idKey) {
        Warn "Enter the Security:IdHashKey used in development (Visual Studio > right-click Hmis.Api > Manage User Secrets)."
        Warn "Press Enter to create a new key only if the database has no patients with ID numbers yet."
        $idKey = Read-Host "IdHashKey"
        if (-not $idKey) { $idKey = NewKey; Warn "A new ID hash key was created." }
    }
    if ($idKey.Length -lt 32) { throw "The IdHashKey must be at least 32 characters." }
    $obj = [ordered]@{
        ConnectionStrings = [ordered]@{ Hmis = "Server=$SqlServer;Database=$Database;Trusted_Connection=True;TrustServerCertificate=True;Application Name=HMIS" }
        Jwt               = [ordered]@{ Key = (NewKey) }
        Security          = [ordered]@{ IdHashKey = $idKey }
        Frontend          = [ordered]@{ Path = 'frontend' }
        Logging           = [ordered]@{ LogLevel = [ordered]@{ Default = 'Information'; 'Microsoft.AspNetCore' = 'Warning' } }
    }
    $obj | ConvertTo-Json -Depth 5 | Set-Content $settings -Encoding UTF8
} else {
    Info "Keeping the existing settings in $settings"
    $j = Get-Content $settings -Raw | ConvertFrom-Json
    $cs = $j.ConnectionStrings.Hmis
    if ((CsPart $cs @('Server', 'Data Source', 'Address', 'Addr')) -ne $SqlServer -or (CsPart $cs @('Database', 'Initial Catalog')) -ne $Database) {
        $j.ConnectionStrings.Hmis = "Server=$SqlServer;Database=$Database;Trusted_Connection=True;TrustServerCertificate=True;Application Name=HMIS"
        $j | ConvertTo-Json -Depth 6 | Set-Content $settings -Encoding UTF8
        Info "Settings now use SQL Server $SqlServer, database $Database."
    }
}

# ------------------------------------------------------------------ IIS app pool and site
Step "IIS site '$SiteName' on port $Port"
$poolPath = "IIS:\AppPools\$SiteName"
if (-not (Test-Path $poolPath)) {
    New-WebAppPool -Name $SiteName | Out-Null
    Info "App pool created."
}
Set-ItemProperty $poolPath -Name managedRuntimeVersion -Value ''           # No Managed Code (ASP.NET Core runs itself)
Set-ItemProperty $poolPath -Name startMode -Value 'AlwaysRunning'
Set-ItemProperty $poolPath -Name processModel.idleTimeout -Value ([TimeSpan]::Zero)
Set-ItemProperty $poolPath -Name recycling.periodicRestart.time -Value ([TimeSpan]::Zero)

$poolUser = "IIS AppPool\$SiteName"
# The app pool may read the app and settings, and write its logs.
& icacls $InstallRoot /grant "${poolUser}:(OI)(CI)RX" /T /Q | Out-Null
& icacls $logDir /grant "${poolUser}:(OI)(CI)M" /T /Q | Out-Null
# The settings folder: only Administrators, SYSTEM and the app pool. Set on the folder only; the files in it inherit it.
& icacls $cfgDir /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "${poolUser}:(OI)(CI)R" /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Could not set the permissions of $cfgDir (icacls code $LASTEXITCODE)." }
& icacls (Join-Path $cfgDir '*') /reset /T /Q | Out-Null     # also repairs files locked by an earlier version of this script
if ($LASTEXITCODE -ne 0) { throw "Could not reset the permissions of the files in $cfgDir (icacls code $LASTEXITCODE)." }

function SitesOn([string]$proto, [int]$p) {
    @(Get-WebBinding -Protocol $proto | Where-Object { $_.bindingInformation -match "^[^:]*:${p}:" } |
        ForEach-Object { $_.ItemXPath -replace ".*name='([^']+)'.*", '$1' } | Where-Object { $_ -ne $SiteName } | Select-Object -Unique)
}
function PortTakenBy([int]$p) {
    # Something other than IIS (http.sys runs as 'System', pid 4) already listening, e.g. Visual Studio's copy of the API.
    $l = Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue | Where-Object { $_.OwningProcess -ne 4 } | Select-Object -First 1
    if ($l) { $pr = Get-Process -Id $l.OwningProcess -ErrorAction SilentlyContinue; return $(if ($pr) { "$($pr.ProcessName) (process $($pr.Id))" } else { "process $($l.OwningProcess)" }) }
    return $null
}
$site = Get-Website -Name $SiteName -ErrorAction SilentlyContinue
$curHttp = $null
if ($site) { $b = Get-WebBinding -Name $SiteName -Protocol http | Select-Object -First 1; if ($b) { $curHttp = [int](($b.bindingInformation -split ':')[1]) } }
if ($Port -le 0) { $Port = $(if ($curHttp) { $curHttp } else { 80 }) }
if ($Port -ne $curHttp) {
    $by = PortTakenBy $Port
    if ($by) { throw "Port $Port is in use by $by. If that is Visual Studio running the API, stop it (or move it to another port in launchSettings.json), then run again." }
}
if (-not $site) {
    $clash = Get-WebBinding | Where-Object { $_.bindingInformation -match "^\*?:${Port}:" }
    if ($clash) {
        $other = ($clash | ForEach-Object { $_.ItemXPath -replace ".*name='([^']+)'.*", '$1' }) -join ', '
        if ($other -match 'Default Web Site') { Warn "Stopping 'Default Web Site' (it also uses port $Port)."; Stop-Website 'Default Web Site'; Set-ItemProperty 'IIS:\Sites\Default Web Site' serverAutoStart False }
        else { throw "Port $Port is already used by IIS site(s): $other. Run again with another -Port, e.g. -Port 8080." }
    }
    New-Website -Name $SiteName -PhysicalPath $appDir -ApplicationPool $SiteName -Port $Port -Force | Out-Null
    Info "Site created."
} elseif ($curHttp -ne $Port) {
    $other = SitesOn 'http' $Port
    if ($other -match 'Default Web Site') { Warn "Stopping 'Default Web Site' (it also uses port $Port)."; Stop-Website 'Default Web Site'; Set-ItemProperty 'IIS:\Sites\Default Web Site' serverAutoStart False }
    elseif ($other) { throw "Port $Port is already used by IIS site(s): $($other -join ', '). Choose another -Port." }
    Get-WebBinding -Name $SiteName -Protocol http | Remove-WebBinding
    New-WebBinding -Name $SiteName -Protocol http -Port $Port -IPAddress '*' | Out-Null
    Info "The site now answers on port $Port (was $curHttp)."
    if ($curHttp -eq 80 -and -not (SitesOn 'http' 80) -and (Get-Website -Name 'Default Web Site' -ErrorAction SilentlyContinue)) {
        Set-ItemProperty 'IIS:\Sites\Default Web Site' serverAutoStart True; Start-Website 'Default Web Site' -ErrorAction SilentlyContinue
        Info "Port 80 is free again: 'Default Web Site' is started again, as it was before HMIS."
    }
}
Set-ItemProperty "IIS:\Sites\$SiteName" -Name applicationDefaults.preloadEnabled -Value $true
# The app's web.config removes WebDAV and adds the ASP.NET Core handler. Windows 10 / 11 IIS locks the 'modules' and
# 'handlers' sections by default (error 500.19, code 0x80070021), so allow them for this site only.
$appcmd = Join-Path $env:windir 'system32\inetsrv\appcmd.exe'
foreach ($sec in 'system.webServer/modules', 'system.webServer/handlers') {
    $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    $o = & $appcmd unlock config "$SiteName/" "-section:$sec" -commit:apphost 2>&1
    $code = $LASTEXITCODE; $ErrorActionPreference = $eap
    if ($code -ne 0 -and ($o | Out-String) -notmatch 'already unlocked') { Warn "Could not unlock $sec for the site: $(($o | Out-String).Trim())" }
}

Get-NetFirewallRule -DisplayName 'HMIS web (TCP *)' -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -ne "HMIS web (TCP $Port)" } | Remove-NetFirewallRule
$rule = "HMIS web (TCP $Port)"
if (-not (Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName $rule -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow -Profile Domain,Private | Out-Null
    Info "Firewall opened for port $Port (domain and private networks only)."
}

# ------------------------------------------------------------------ secure address (https)
$httpsOn = $false
$cerFile = ''
$prevHttps = $null
try { $prevHttps = [int](Get-Content $settings -Raw | ConvertFrom-Json).Https.Port } catch { }
if ($HttpsPort -le 0) { $HttpsPort = $(if ($prevHttps) { $prevHttps } else { 443 }) }
if (($CertThumbprint -or $SelfSignedCert) -and $HttpsPort -eq $Port) { throw "http and https cannot share port $Port. Use another -HttpsPort, e.g. -HttpsPort $($Port + 1)." }
if ($CertThumbprint -or $SelfSignedCert) {
    Step "Secure address (https) on port $HttpsPort"
    $ipList = @((Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' }).IPAddress)
    if ($CertThumbprint) {
        $thumb = ($CertThumbprint -replace '[^0-9A-Fa-f]', '').ToUpper()
        $cert = Get-Item "Cert:\LocalMachine\My\$thumb" -ErrorAction SilentlyContinue
        if (-not $cert) { throw "No certificate with thumbprint $thumb in 'Local Computer > Personal'. Import the certificate from IT there first (with its private key)." }
        if (-not $cert.HasPrivateKey) { throw "The certificate $thumb has no private key. Ask IT for the .pfx file (with the key) and import that." }
        if ($cert.NotAfter -lt (Get-Date)) { throw "The certificate $thumb expired on $($cert.NotAfter.ToString('d MMM yyyy'))." }
        Info "Using the certificate '$($cert.Subject)' (valid till $($cert.NotAfter.ToString('d MMM yyyy')))."
    } else {
        $dns = @($env:COMPUTERNAME, 'localhost')
        try { $fqdn = [System.Net.Dns]::GetHostEntry($env:COMPUTERNAME).HostName; if ($fqdn -and $fqdn -ne $env:COMPUTERNAME) { $dns += $fqdn } } catch { }
        $ips = @($ipList) + @('127.0.0.1')
        foreach ($h in $HostNames) { foreach ($x in ($h -split ',')) { $x = $x.Trim(); if (-not $x) { continue }; if ($x -match '^\d{1,3}(\.\d{1,3}){3}$') { $ips += $x } else { $dns += $x } } }
        $dns = @($dns | Select-Object -Unique); $ips = @($ips | Select-Object -Unique)
        $cert = $null
        if (-not $NewCertificate) {
            $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.FriendlyName -eq 'HMIS' -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(30) } |
                Sort-Object NotAfter -Descending | Select-Object -First 1
            if ($cert) { Info "Keeping the existing HMIS certificate (valid till $($cert.NotAfter.ToString('d MMM yyyy'))). Add -NewCertificate to make a fresh one." }
        }
        if (-not $cert) {
            $san = (($dns | ForEach-Object { "DNS=$_" }) + ($ips | ForEach-Object { "IPAddress=$_" })) -join '&'
            $cert = New-SelfSignedCertificate -Subject "CN=$($env:COMPUTERNAME) HMIS" -FriendlyName 'HMIS' -CertStoreLocation 'Cert:\LocalMachine\My' `
                -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 -NotAfter (Get-Date).AddYears(3) -KeyUsage DigitalSignature, KeyEncipherment `
                -TextExtension @("2.5.29.17={text}$san", '2.5.29.37={text}1.3.6.1.5.5.7.3.1')
            Info "Made a certificate for: $(($dns + $ips) -join ', ') (valid till $($cert.NotAfter.ToString('d MMM yyyy')))."
            Warn "Install the new HMIS-certificate.cer on every PC (see below), or browsers will warn that the address is not secure."
        }
        # The server trusts its own certificate; other PCs need the .cer file (Group Policy, or double-click > Install > Local Machine > Trusted Root).
        $root = Get-Item "Cert:\LocalMachine\Root\$($cert.Thumbprint)" -ErrorAction SilentlyContinue
        if (-not $root) {
            $tmp = Join-Path $env:TEMP 'hmis-cert.cer'
            Export-Certificate -Cert $cert -FilePath $tmp -Type CERT | Out-Null
            Import-Certificate -FilePath $tmp -CertStoreLocation 'Cert:\LocalMachine\Root' | Out-Null
            Remove-Item $tmp -Force
        }
        $cerFile = Join-Path $cfgDir 'HMIS-certificate.cer'
        Export-Certificate -Cert $cert -FilePath $cerFile -Type CERT | Out-Null
        & icacls $cerFile /grant '*S-1-5-32-545:R' /Q | Out-Null   # the public part: anyone may read it
        $thumb = $cert.Thumbprint
    }
    # The https binding of the site, and the certificate on that port.
    if ($prevHttps -ne $HttpsPort) { $by = PortTakenBy $HttpsPort; if ($by) { throw "Port $HttpsPort is in use by $by. Stop it, or choose another -HttpsPort." } }
    # Only one https port for the site: remove any other (and its certificate binding, if no other site uses that port).
    foreach ($ob in @(Get-WebBinding -Name $SiteName -Protocol https | Where-Object { [int](($_.bindingInformation -split ':')[1]) -ne $HttpsPort })) {
        $op = [int](($ob.bindingInformation -split ':')[1])
        $ob | Remove-WebBinding
        if (-not (SitesOn 'https' $op)) { Remove-Item "IIS:\SslBindings\0.0.0.0!$op" -Force -ErrorAction SilentlyContinue }
        Get-NetFirewallRule -DisplayName "HMIS secure web (TCP $op)" -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        Info "https moved from port $op to $HttpsPort."
    }
    if (-not (Get-WebBinding -Name $SiteName -Protocol https -Port $HttpsPort -ErrorAction SilentlyContinue)) {
        $clash = Get-WebBinding -Protocol https | Where-Object { $_.bindingInformation -match "^\*?:${HttpsPort}:" }
        if ($clash) {
            $other = ($clash | ForEach-Object { $_.ItemXPath -replace ".*name='([^']+)'.*", '$1' }) -join ', '
            throw "Port $HttpsPort is already used for https by IIS site(s): $other. Run again with another -HttpsPort, e.g. -HttpsPort 8443."
        }
        New-WebBinding -Name $SiteName -Protocol https -Port $HttpsPort -IPAddress '*' | Out-Null
    }
    $sslPath = "IIS:\SslBindings\0.0.0.0!$HttpsPort"
    $current = Get-Item $sslPath -ErrorAction SilentlyContinue
    if (-not $current -or $current.Thumbprint -ne $thumb) {
        if ($current) { Remove-Item $sslPath -Force }
        Get-Item "Cert:\LocalMachine\My\$thumb" | New-Item $sslPath | Out-Null
    }
    $rule2 = "HMIS secure web (TCP $HttpsPort)"
    if (-not (Get-NetFirewallRule -DisplayName $rule2 -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -DisplayName $rule2 -Direction Inbound -Protocol TCP -LocalPort $HttpsPort -Action Allow -Profile Domain,Private | Out-Null
        Info "Firewall opened for port $HttpsPort."
    }
    $httpsOn = $true
    Info "https is ready; plain http will forward to it."
}
# The app learns the https port from its settings (it then forwards plain http to https).
$j = Get-Content $settings -Raw | ConvertFrom-Json
$hasHttps = $j.PSObject.Properties.Name -contains 'Https'
if ($httpsOn) {
    if ($hasHttps) { $j.Https = [pscustomobject]@{ Port = $HttpsPort } } else { $j | Add-Member -NotePropertyName Https -NotePropertyValue ([pscustomobject]@{ Port = $HttpsPort }) }
    $j | ConvertTo-Json -Depth 6 | Set-Content $settings -Encoding UTF8
} elseif ($hasHttps) {
    Info "https stays on port $($j.Https.Port), as set up before (run with -CertThumbprint or -SelfSignedCert to change it)."
    $httpsOn = $true; $HttpsPort = [int]$j.Https.Port
}

# ------------------------------------------------------------------ take the site offline
Step "Taking the site offline for the update"
$offline = Join-Path $appDir 'app_offline.htm'
@"
<!doctype html><html><head><meta charset="utf-8"><title>HMIS is being updated</title><meta http-equiv="refresh" content="15">
<style>body{font:16px/1.5 Segoe UI,Arial,sans-serif;display:grid;place-items:center;height:100vh;margin:0;background:#f4f7f6;color:#123}div{text-align:center}</style></head>
<body><div><h1>HMIS is being updated</h1><p>This takes about a minute. The page reloads by itself.</p></div></body></html>
"@ | Set-Content $offline -Encoding UTF8
Start-Sleep -Seconds 3

try {
    # ------------------------------------------------------------------ back up the current version
    if (Test-Path (Join-Path $appDir 'Hmis.Api.dll')) {
        Step "Backing up the current version"
        $bakZip = Join-Path $bakDir "app-$stamp.zip"
        Get-ChildItem $appDir -Exclude 'app_offline.htm' | Compress-Archive -DestinationPath $bakZip -Force
        Info "Saved $bakZip"
        Get-ChildItem $bakDir -Filter 'app-*.zip' | Sort-Object LastWriteTime -Descending | Select-Object -Skip 10 | Remove-Item -Force   # keep the last 10
    }

    # ------------------------------------------------------------------ database
    if (-not $SkipDatabase) {
        Step "Database $Database on $SqlServer"
        function Sql([string]$query, [string]$db = $Database) {
            $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
            $out = & sqlcmd -S $SqlServer -d $db -E -b -I -h -1 -W -Q "SET NOCOUNT ON; $query" 2>&1
            $code = $LASTEXITCODE; $ErrorActionPreference = $eap
            if ($code -ne 0) { throw "SQL failed: $query`n$(($out | Out-String).Trim())" }
            return $out
        }
        $exists = (Sql "SELECT COUNT(*) FROM sys.databases WHERE name = N'$Database'" 'master' | Select-Object -First 1).Trim()
        if ($exists -ne '1') { throw "Database $Database does not exist on $SqlServer. Create it (or restore a backup of it) first, then run again." }

        $sqlBakDir = ''
        if (-not $SkipDbBackup) {
            # Written to SQL Server's own backup folder, which its service account can always write to (works on SQL Express too).
            $bakName = "$Database-hmis-$stamp.bak"
            Sql "BACKUP DATABASE [$Database] TO DISK = N'$bakName' WITH COPY_ONLY, INIT" 'master' | Out-Null
            $sqlBakDir = (Sql "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(400))" 'master' | Select-Object -First 1).Trim()
            Info "Database backed up to $sqlBakDir\$bakName"
            if ($sqlBakDir -and (Test-Path $sqlBakDir)) {
                Get-ChildItem $sqlBakDir -Filter "$Database-hmis-*.bak" | Sort-Object LastWriteTime -Descending | Select-Object -Skip 5 | Remove-Item -Force -ErrorAction SilentlyContinue   # keep the last 5
            }
        }

        # The app pool signs in to SQL Server as itself (Windows authentication).
        Sql @"
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'$poolUser') CREATE LOGIN [$poolUser] FROM WINDOWS;
"@ 'master' | Out-Null
        Sql @"
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'$poolUser') CREATE USER [$poolUser] FOR LOGIN [$poolUser];
ALTER ROLE db_datareader ADD MEMBER [$poolUser];
ALTER ROLE db_datawriter ADD MEMBER [$poolUser];
GRANT EXECUTE TO [$poolUser];
"@ | Out-Null
        Info "SQL login for $poolUser is ready."

        # Which change scripts have run (dbo.HmisSchemaVersion keeps the list).
        Sql @"
IF OBJECT_ID('dbo.HmisSchemaVersion') IS NULL
    CREATE TABLE dbo.HmisSchemaVersion (ScriptName nvarchar(200) NOT NULL PRIMARY KEY, AppliedAt datetime2(0) NOT NULL DEFAULT (sysdatetime()), AppliedBy nvarchar(100) NOT NULL DEFAULT (suser_sname()));
"@ | Out-Null
        $scripts = Get-ChildItem $newDb -Filter '*.sql' | Where-Object { $_.Name -match '^\d{3}_' } | Sort-Object Name
        $hasSchema = (Sql "SELECT CASE WHEN OBJECT_ID('core.Facility') IS NULL THEN 0 ELSE 1 END" | Select-Object -First 1).Trim() -eq '1'
        foreach ($s in $scripts) {
            $num = [int]$s.Name.Substring(0, 3)
            $done = (Sql "SELECT COUNT(*) FROM dbo.HmisSchemaVersion WHERE ScriptName = N'$($s.Name)'" | Select-Object -First 1).Trim() -eq '1'
            if ($done) { continue }
            $baseline = ($num -le $BaselineUpTo) -or ($hasSchema -and $num -le 2)    # 001/002 create the database from empty: never re-run them
            if ($baseline) {
                Sql "INSERT dbo.HmisSchemaVersion (ScriptName) VALUES (N'$($s.Name)')" | Out-Null
                Info "Marked as already applied: $($s.Name)"
                continue
            }
            Info "Running $($s.Name)..."
            $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
            $out = & sqlcmd -S $SqlServer -d $Database -E -b -I -i $s.FullName 2>&1
            $code = $LASTEXITCODE; $ErrorActionPreference = $eap
            if ($code -ne 0) { throw "Database script $($s.Name) failed:`n$($out -join "`n")`nThe database backup is in $sqlBakDir." }
            Sql "INSERT dbo.HmisSchemaVersion (ScriptName) VALUES (N'$($s.Name)')" | Out-Null
            $hasSchema = $true
        }
        Info "Database is up to date."
    }

    # ------------------------------------------------------------------ copy the new version
    Step "Copying the new version"
    & robocopy $newApp $appDir /MIR /NFL /NDL /NJH /NJS /NP /R:2 /W:2 /XF app_offline.htm appsettings.Production.json /XD logs | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying the files failed (robocopy code $LASTEXITCODE)." }
    Copy-Item $settings (Join-Path $appDir 'appsettings.Production.json') -Force
    Copy-Item (Join-Path $release 'release.json') (Join-Path $appDir 'release.json') -Force -ErrorAction SilentlyContinue

    # Logs of start-up errors go to C:\HMIS\logs (handy when the site shows "500.30").
    $webConfig = Join-Path $appDir 'web.config'
    if (Test-Path $webConfig) {
        [xml]$wc = Get-Content $webConfig
        $node = $wc.SelectSingleNode('//aspNetCore')
        if ($node) {
            $node.SetAttribute('stdoutLogEnabled', 'true')
            $node.SetAttribute('stdoutLogFile', (Join-Path $logDir 'stdout'))
            $vars = $node.SelectSingleNode('environmentVariables')
            if (-not $vars) { $vars = $wc.CreateElement('environmentVariables'); $node.AppendChild($vars) | Out-Null }
            if (-not $vars.SelectSingleNode("environmentVariable[@name='ASPNETCORE_ENVIRONMENT']")) {
                $e = $wc.CreateElement('environmentVariable'); $e.SetAttribute('name', 'ASPNETCORE_ENVIRONMENT'); $e.SetAttribute('value', 'Production'); $vars.AppendChild($e) | Out-Null
            }
            $wc.Save($webConfig)
        }
    }
    & icacls $appDir /grant "${poolUser}:(OI)(CI)RX" /T /Q | Out-Null
}
finally {
    # ------------------------------------------------------------------ back online
    Remove-Item $offline -Force -ErrorAction SilentlyContinue
}

Step "Starting"
if ((Get-WebAppPoolState $SiteName).Value -ne 'Started') { Start-WebAppPool $SiteName } else { Restart-WebAppPool $SiteName }
if ((Get-WebsiteState $SiteName).Value -ne 'Started') { Start-Website $SiteName }
Start-Sleep -Seconds 4
$url = "http://localhost:$Port"
try {
    $h = Invoke-WebRequest "$url/api/health" -UseBasicParsing -TimeoutSec 30
    Info "Health check: $($h.StatusCode) $($h.Content)"
} catch {
    Warn "The health check failed: $($_.Exception.Message)"
    $detail = $_.ErrorDetails.Message
    if ($detail) {
        $txt = ($detail -replace '<[^>]+>', ' ' -replace '&nbsp;', ' ' -replace '&quot;', '"' -replace '&lt;', '<' -replace '&gt;', '>' -replace '\s+', ' ').Trim()
        $m = [regex]::Match($txt, '(HTTP Error [0-9.]+ .{0,600})')
        Warn $(if ($m.Success) { $m.Groups[1].Value } else { $txt.Substring(0, [Math]::Min(600, $txt.Length)) })
    }
    Warn "Look at the newest file in $logDir and the Windows Event Viewer (Application log, source 'IIS AspNetCore Module V2')."
    exit 1
}
$ips = (Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' }).IPAddress
Write-Host ""
Write-Host "HMIS is running." -ForegroundColor Green
Write-Host "  On this server:   $url/"
if ($httpsOn) {
    $hp = $(if ($HttpsPort -ne 443) { ":$HttpsPort" } else { '' })
    foreach ($ip in $ips) { Write-Host "  From other PCs:   https://$ip$hp/" }
    Write-Host "  By name:          https://$env:COMPUTERNAME$hp/"
    if ($cerFile) {
        Write-Host ""
        Write-Host "  Certificate for the PCs: $cerFile" -ForegroundColor Yellow
        Write-Host "  Give it to IT to push by Group Policy (Trusted Root Certification Authorities), or on each PC:"
        Write-Host "  double-click it > Install Certificate > Local Machine > 'Trusted Root Certification Authorities' > Finish."
    }
} else {
    foreach ($ip in $ips) { Write-Host "  From other PCs:   http://$ip$(if ($Port -ne 80) { ":$Port" })/" }
    Write-Host "  By name:          http://$env:COMPUTERNAME$(if ($Port -ne 80) { ":$Port" })/"
    Write-Host "  (No https yet: the patient-photo camera works only on the server itself. Run again with -SelfSignedCert or -CertThumbprint.)" -ForegroundColor Yellow
}
Write-Host "  App backups:      $bakDir"
if ($sqlBakDir) { Write-Host "  Database backups: $sqlBakDir" }
