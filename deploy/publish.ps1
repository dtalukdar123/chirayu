<#
  HMIS - make a release package (run on the development PC).

  What it does
    1. dotnet publish the API in Release mode
    2. copies the front-end (frontend\) next to it
    3. copies the database change scripts (database\*.sql)
    4. zips it all into deploy\releases\HMIS-<date>-<time>.zip

  Usage (PowerShell, from the project folder D:\HMIS JECRC\hmis):
    powershell -ExecutionPolicy Bypass -File .\deploy\publish.ps1

  Then run deploy\install.ps1 on the server (it can be this same PC).
#>
[CmdletBinding()]
param(
    [string]$ProjectRoot = ''
)
$ErrorActionPreference = 'Stop'
# This script's own folder (deploy\). Windows PowerShell 5.1 does not fill $PSScriptRoot while reading the parameters, so it is worked out here.
$here = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Definition }
if (-not $ProjectRoot) { $ProjectRoot = Split-Path -Parent $here }

$api      = Join-Path $ProjectRoot 'api\Hmis.Api\Hmis.Api.csproj'
$frontend = Join-Path $ProjectRoot 'frontend'
$database = Join-Path $ProjectRoot 'database'
if (-not (Test-Path $api)) { throw "Cannot find $api. Run this from the project folder or pass -ProjectRoot." }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw "The .NET SDK (dotnet) is not installed on this PC." }

$stamp   = Get-Date -Format 'yyyyMMdd-HHmm'
$name    = "HMIS-$stamp"
$work    = Join-Path $here "releases\$name"
$appOut  = Join-Path $work 'app'
New-Item -ItemType Directory -Force -Path $appOut | Out-Null

Write-Host "1/4  Publishing the API (Release)..." -ForegroundColor Cyan
& dotnet publish $api -c Release -o $appOut --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed. Fix the build errors shown above, then run again." }

# Settings with secrets never go into a package: the server keeps its own appsettings.Production.json.
Get-ChildItem $appOut -Filter 'appsettings.Development.json' -ErrorAction SilentlyContinue | Remove-Item -Force
Get-ChildItem $appOut -Filter 'appsettings.Production.json' -ErrorAction SilentlyContinue | Remove-Item -Force

Write-Host "2/4  Copying the front-end..." -ForegroundColor Cyan
$feOut = Join-Path $appOut 'frontend'
Copy-Item $frontend $feOut -Recurse -Force
# The released front-end always talks to the API that serves it.
$cfgJs = Join-Path $feOut 'assets\config.js'
if (Test-Path $cfgJs) {
    $txt = Get-Content $cfgJs -Raw
    $txt = [regex]::Replace($txt, "apiBase:\s*'[^']*'", "apiBase: 'same-origin'")
    Set-Content -Path $cfgJs -Value $txt -Encoding UTF8
}

Write-Host "3/4  Copying database scripts..." -ForegroundColor Cyan
$dbOut = Join-Path $work 'database'
New-Item -ItemType Directory -Force -Path $dbOut | Out-Null
Get-ChildItem $database -Filter '*.sql' | Where-Object { $_.Name -notlike '000_*' } | Copy-Item -Destination $dbOut
Copy-Item (Join-Path $here 'install.ps1') $work

# Record what went into the release.
$commit = ''
if (Get-Command git -ErrorAction SilentlyContinue) { try { $commit = (& git -C $ProjectRoot rev-parse --short HEAD 2>$null) } catch { } }
@{ release = $name; builtAt = (Get-Date).ToString('s'); builtBy = $env:USERNAME; machine = $env:COMPUTERNAME; commit = $commit } |
    ConvertTo-Json | Set-Content (Join-Path $work 'release.json') -Encoding UTF8

Write-Host "4/4  Zipping..." -ForegroundColor Cyan
$zip = Join-Path $here "releases\$name.zip"
Compress-Archive -Path (Join-Path $work '*') -DestinationPath $zip -Force

Write-Host ""
Write-Host "Release ready: $zip" -ForegroundColor Green
Write-Host "Folder:        $work"
Write-Host "Next: on the server, run (as Administrator):"
Write-Host "  powershell -ExecutionPolicy Bypass -File `"$work\install.ps1`""
