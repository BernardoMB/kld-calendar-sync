# One command: restore, test, publish (self-contained win-x64), build the MSI, copy it to calendar-sync\KldCalendarSync.msi
#   powershell -ExecutionPolicy Bypass -File .\build.ps1 [-SkipTests]
param([switch] $SkipTests, [string] $Configuration = 'Release')
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$creds = Join-Path $PSScriptRoot '..\google_credentials.json'
if (-not (Test-Path $creds)) { throw "google_credentials.json not found in the repo root ($creds). The MSI needs it." }

function Step($name, [scriptblock] $block) {
    Write-Host "==> $name" -ForegroundColor Cyan
    & $block
    if ($LASTEXITCODE -ne 0) { throw "$name failed (exit $LASTEXITCODE)" }
}

$artifacts = Join-Path $PSScriptRoot 'artifacts'
$publish = Join-Path $artifacts 'publish'
$generated = Join-Path $artifacts 'generated'
Remove-Item -Recurse -Force $publish, $generated -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $publish, $generated | Out-Null

if (-not (Test-Path (Join-Path $PSScriptRoot 'assets\kld.ico'))) {
    Step 'Generate icon' { powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'scripts\make-icon.ps1') }
}

Step 'Restore' { dotnet restore KldCalendarSync.sln --nologo }
Step 'Build' { dotnet build KldCalendarSync.sln -c $Configuration --no-restore --nologo }
if (-not $SkipTests) {
    Step 'Test' { dotnet test tests\KldSync.Tests\KldSync.Tests.csproj -c $Configuration --no-build --nologo }
}

Step 'Publish service' {
    dotnet publish src\KldSync.Service\KldSync.Service.csproj -c $Configuration -r win-x64 --self-contained true `
        -o (Join-Path $publish 'service') --nologo -p:PublishSingleFile=false
}
Step 'Publish tray' {
    dotnet publish src\KldSync.Tray\KldSync.Tray.csproj -c $Configuration -r win-x64 --self-contained true `
        -o (Join-Path $publish 'tray') --nologo -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=none
}
Get-ChildItem (Join-Path $publish 'service') -Filter *.pdb | Remove-Item

# A fresh ProductCode per build (MajorUpgrade replaces older builds); uninstall.cmd is generated with it.
$productCode = '{' + ([guid]::NewGuid().ToString().ToUpperInvariant()) + '}'
@"
@echo off
rem Uninstalls KLD Calendar Sync (removes the service, the tray, all program files and %ProgramData%\KldCalendarSync).
rem The Google calendar "KLD" and its events are NOT touched.
msiexec.exe /x $productCode
"@ | Set-Content -Encoding ascii (Join-Path $generated 'uninstall.cmd')

Step 'Build MSI' {
    dotnet build installer\KldSync.Installer.wixproj -c $Configuration --nologo `
        -p:PublishRoot="$publish" -p:CredsFile="$((Resolve-Path $creds).Path)" -p:ProductCode="$productCode"
}

$msi = Get-ChildItem -Recurse (Join-Path $PSScriptRoot 'installer\bin') -Filter KldCalendarSync.msi | Sort-Object LastWriteTime -Descending | Select-Object -First 1
Copy-Item $msi.FullName (Join-Path $PSScriptRoot 'KldCalendarSync.msi') -Force
Write-Host ("MSI: {0} ({1:N1} MB), ProductCode {2}" -f (Join-Path $PSScriptRoot 'KldCalendarSync.msi'), ($msi.Length / 1MB), $productCode) -ForegroundColor Green
