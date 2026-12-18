# Reproducible release: restore, Release build, tests, self-contained win-x64 publish and ZIP.
# Usage (from any folder):  powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
# Output: artifacts\NetworkBeast-win-x64\ (portable folder) and artifacts\NetworkBeast-<version>-win-x64.zip
# Not code-signed (no certificate). No installer is produced.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
$out = Join-Path $root 'artifacts\NetworkBeast-win-x64'
$zip = Join-Path $root "artifacts\NetworkBeast-$version-win-x64.zip"

Write-Host "== restore"; dotnet restore NetworkBeast.slnx
if ($LASTEXITCODE) { throw 'restore failed' }
Write-Host "== build (Release)"; dotnet build NetworkBeast.slnx -c Release --no-restore
if ($LASTEXITCODE) { throw 'build failed' }
Write-Host "== test (Release)"; dotnet test NetworkBeast.slnx -c Release --no-build
if ($LASTEXITCODE) { throw 'tests failed' }

if (Test-Path $out) { Remove-Item -Recurse -Force $out }
Write-Host "== publish self-contained win-x64"
dotnet publish src\NetworkBeast.App\NetworkBeast.App.csproj -c Release -r win-x64 --self-contained true -o $out -p:DebugType=none
if ($LASTEXITCODE) { throw 'publish failed' }

Copy-Item LICENSE, README.md, PRIVACY.md, FEATURES.md, FEATURE_STATUS.md -Destination $out
if (Test-Path $zip) { Remove-Item -Force $zip }
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip
$size = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "== done: $out"
Write-Host "== zip:  $zip ($size MB)"
