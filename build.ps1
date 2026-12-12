<#
.SYNOPSIS
    Builds ReelPrep from source: runs the tests, then makes ReelPrep.exe as a single file that needs nothing else
    installed, zipped with a checksum file.

.DESCRIPTION
    Needs the .NET 10 SDK (free, from https://dotnet.microsoft.com/download). The tests also need MKVToolNix and
    FFmpeg (winget install MoritzBunkus.MKVToolNix Gyan.FFmpeg); use -SkipTests to build without them.
    Run it from the folder this file is in:

        powershell -ExecutionPolicy Bypass -File .\build.ps1

    The result is in .\dist:
        ReelPrep-<version>-win-x64\ReelPrep.exe   the app
        ReelPrep-<version>-win-x64.zip            the app, plus LICENSE and README
        SHA256SUMS.txt                            checksums of the exe and the zip

.PARAMETER SkipTests
    Build without running the tests first (faster, but you lose the check).

.PARAMETER Runtime
    The platform to build for. win-x64 (default) or win-arm64.
#>
param(
    [switch]$SkipTests,
    [ValidateSet('win-x64', 'win-arm64')][string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

function Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }

# 1. The .NET SDK must be there.
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $default = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    if (Test-Path $default) { $env:PATH = (Split-Path $default) + ';' + $env:PATH }
    else { throw 'The .NET SDK is not installed. Get the .NET 10 SDK from https://dotnet.microsoft.com/download and run this again.' }
}
Step "Using .NET SDK $(dotnet --version)"

[xml]$props = Get-Content (Join-Path $PSScriptRoot 'Directory.Build.props')
$version = $props.Project.PropertyGroup.Version
$name = "ReelPrep-$version-$Runtime"
$dist = Join-Path $PSScriptRoot 'dist'
$out = Join-Path $dist $name
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory $out | Out-Null

# 2. Tests: the safe-replace and verify checks run on generated test videos before anything is built for use.
if (-not $SkipTests) {
    Step 'Running the tests'
    dotnet test tests/ReelPrep.Tests/ReelPrep.Tests.csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; nothing was built.' }
}

# 3. A single-file, self-contained exe (the .NET runtime is inside; nothing to install).
Step "Building ReelPrep.exe ($Runtime)"
dotnet publish src/ReelPrep.App/ReelPrep.App.csproj -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o (Join-Path $dist 'tmp-app')
if ($LASTEXITCODE -ne 0) { throw 'Building the app failed.' }

Copy-Item (Join-Path $dist 'tmp-app\ReelPrep.exe') $out
Copy-Item LICENSE, README.md $out
Remove-Item (Join-Path $dist 'tmp-app') -Recurse -Force

# 4. Zip and checksums.
Step 'Packing'
$zip = Join-Path $dist "$name.zip"
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip
$sums = foreach ($file in @((Join-Path $out 'ReelPrep.exe'), $zip)) {
    $hash = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant()
    $rel = $file.Substring($dist.Length + 1).Replace('\', '/')
    "$hash  $rel"
}
$sums | Set-Content (Join-Path $dist 'SHA256SUMS.txt') -Encoding ascii

Step 'Done'
Get-ChildItem $out, $zip | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize
Write-Host "Checksums (dist\SHA256SUMS.txt):"
$sums | ForEach-Object { Write-Host "  $_" }
