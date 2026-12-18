<#
  Sets the AI service for the consultation scribe (appsettings section "Ai", change 074).
  The key is typed here, hidden, and written only to the server's settings file(s); it never goes into the project.
    -InstallRoot  the hospital server's install folder (default C:\HMIS): C:\HMIS\config\appsettings.Production.json
    also offers the MonsterASP demo's settings: %USERPROFILE%\.chirayu\monsterasp\appsettings.Production.json
  Then run Deploy-HMIS.bat (and / or Deploy-MonsterASP.bat) to copy the settings in and restart the app.
#>
param([string]$InstallRoot = 'C:\HMIS')
$ErrorActionPreference = 'Stop'

$files = @(
    @{ Name = 'Hospital server'; Path = (Join-Path $InstallRoot 'config\appsettings.Production.json'); Deploy = 'Deploy-HMIS.bat' },
    @{ Name = 'MonsterASP demo'; Path = (Join-Path $env:USERPROFILE '.chirayu\monsterasp\appsettings.Production.json'); Deploy = 'Deploy-MonsterASP.bat' }
) | Where-Object { Test-Path $_.Path }
if (-not $files) { Write-Host "No settings file found (looked in $InstallRoot\config and $env:USERPROFILE\.chirayu\monsterasp). Install the HMIS first." -ForegroundColor Red; exit 1 }

Write-Host ''
Write-Host 'AI scribe: choose the AI service' -ForegroundColor Cyan
Write-Host '  1  Google Gemini'
Write-Host '  2  Claude (Anthropic)'
Write-Host '  3  OpenAI'
Write-Host '  4  Switch the AI off (practice mode)'
$c = Read-Host 'Number'
$provider = @{ '1' = 'GEMINI'; '2' = 'ANTHROPIC'; '3' = 'OPENAI'; '4' = 'PRACTICE' }[$c.Trim()]
if (-not $provider) { Write-Host 'Nothing changed.'; exit 1 }

$key = ''
if ($provider -ne 'PRACTICE') {
    $sec = Read-Host 'Paste the API key (it is not shown)' -AsSecureString
    $key = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec)).Trim()
    if ($key.Length -lt 20) { Write-Host 'That does not look like an API key. Nothing changed.' -ForegroundColor Red; exit 1 }
}
$model = (Read-Host 'Model (press Enter for the default)').Trim()

foreach ($f in $files) {
    $ans = Read-Host "Write it to the $($f.Name) settings ($($f.Path))? [Y/n]"
    if ($ans -match '^[nN]') { continue }
    $raw = Get-Content $f.Path -Raw -Encoding UTF8
    $json = $raw | ConvertFrom-Json
    $ai = [ordered]@{ Provider = $provider; ApiKey = $key; Model = $model }
    if ($json.PSObject.Properties['Ai']) { $json.Ai = [pscustomobject]$ai } else { $json | Add-Member -NotePropertyName 'Ai' -NotePropertyValue ([pscustomobject]$ai) }
    $bak = $f.Path + '.' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.bak'
    Copy-Item $f.Path $bak
    $out = $json | ConvertTo-Json -Depth 30
    [IO.File]::WriteAllText($f.Path, $out, (New-Object Text.UTF8Encoding($false)))
    Write-Host "  Saved. The old file is kept as $bak" -ForegroundColor Green
    Write-Host "  Now run $($f.Deploy) to put it into use." -ForegroundColor Yellow
}
$key = $null
Write-Host ''
Write-Host 'Done. In a consultation, the AI scribe panel shows the service name instead of "Practice mode" once the app has been deployed again.'
