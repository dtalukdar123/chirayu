<#
  Sanjeevani HMIS: go-live reset. Clears the test entries and keeps the masters (see golive-reset.sql for the full list).
  Run GoLive-Reset.bat (asks for Administrator rights). Steps:
    1. reads the database from C:\HMIS\config\appsettings.Production.json,
    2. asks you to type the database name to confirm,
    3. takes a full backup of the database (kept; restore it to undo),
    4. stops the HMIS site, runs golive-reset.sql, starts the site again.
#>
param([string]$InstallRoot = 'C:\HMIS', [string]$SiteName = 'HMIS')
$ErrorActionPreference = 'Stop'
function Step($t) { Write-Host ""; Write-Host "== $t" -ForegroundColor Cyan }

$cfg = Join-Path $InstallRoot 'config\appsettings.Production.json'
if (-not (Test-Path $cfg)) { throw "Settings not found: $cfg. Is the HMIS installed on this PC?" }
$cs = (Get-Content $cfg -Raw | ConvertFrom-Json).ConnectionStrings.Hmis
function Part([string]$k) { foreach ($p in $cs -split ';') { $kv = $p -split '=', 2; if ($kv.Count -eq 2 -and $kv[0].Trim() -ieq $k) { return $kv[1].Trim() } }; return $null }
$server = (Part 'Server'); if (-not $server) { $server = Part 'Data Source' }
$db = (Part 'Database'); if (-not $db) { $db = Part 'Initial Catalog' }
if (-not $server -or -not $db) { throw "Could not read the server and database from the connection string in $cfg" }
$server = $server -replace '\\\\', '\'
if (-not (Get-Command sqlcmd -ErrorAction SilentlyContinue)) { throw "sqlcmd was not found (it is installed with the HMIS prerequisites)." }
$sqlFile = Join-Path $PSScriptRoot 'golive-reset.sql'

Write-Host ""
Write-Host "  GO-LIVE RESET of database [$db] on $server" -ForegroundColor Yellow
Write-Host "  Clears: patients, visits, bills, receipts, admissions, lab/radiology orders, pharmacy sales, stock,"
Write-Host "          purchase documents, doctors, employees and HR records, wards/rooms/beds, users other than"
Write-Host "          administrators, CRM, blood-bank donors/units, assets, tickets, audit trail, ABDM messages."
Write-Host "  Keeps:  organisation, units, departments, lookups, payers, services, tariffs, packages, bed types,"
Write-Host "          items, stores, suppliers, lab/radiology set-up, drugs, templates, HR set-up, forms, reports,"
Write-Host "          roles and permissions, administrator logins."
Write-Host "  All numbers (UHID, bills, receipts, IP numbers ...) start again at 1."
Write-Host "  A full backup is taken first; restoring it undoes the reset."
Write-Host ""
$typed = Read-Host "  Type the database name ($db) to go ahead, or anything else to stop"
if ($typed -cne $db) { Write-Host "  Stopped. Nothing was changed."; exit 1 }

function Sql([string]$q, [string]$d = $db) {
    $out = & sqlcmd -S $server -d $d -E -b -I -h -1 -W -Q "SET NOCOUNT ON; $q" 2>&1
    if ($LASTEXITCODE -ne 0) { throw "SQL failed: $q`n$(($out | Out-String).Trim())" }
    return $out
}

Step "Backing up the database"
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$bak = "$db-golive-before-reset-$stamp.bak"
Sql "BACKUP DATABASE [$db] TO DISK = N'$bak' WITH COPY_ONLY, INIT" 'master' | Out-Null
$bakDir = (Sql "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(400))" 'master' | Select-Object -First 1).Trim()
Write-Host "   Saved $bakDir\$bak"

Import-Module WebAdministration -ErrorAction SilentlyContinue
$pool = $null
if (Get-Command Get-WebAppPoolState -ErrorAction SilentlyContinue) {
    try { if ((Get-WebAppPoolState $SiteName).Value -eq 'Started') { Stop-WebAppPool $SiteName; $pool = $SiteName; Start-Sleep -Seconds 3 } } catch { }
}
try {
    Step "Clearing the test entries"
    $out = & sqlcmd -S $server -d $db -E -b -I -i $sqlFile 2>&1
    $code = $LASTEXITCODE
    $out | ForEach-Object { Write-Host "   $_" }
    if ($code -ne 0) { throw "The reset failed and was rolled back: nothing was changed. The backup above is kept." }
} finally {
    if ($pool) { Step "Starting the HMIS again"; Start-WebAppPool $pool }
}
Write-Host ""
Write-Host "Done. Sign in as the administrator. To undo: restore $bakDir\$bak in SQL Server Management Studio." -ForegroundColor Green
