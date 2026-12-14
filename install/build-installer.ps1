<#
.SYNOPSIS
    Builds a distributable installer EXE for Kanizu Revit.
.DESCRIPTION
    1) Builds Release output into install/dist (via build-release.ps1)
    2) Compiles install/RevitGeoSuite.iss with Inno Setup (ISCC.exe)

    Requires Inno Setup 6:
      https://jrsoftware.org/isinfo.php
#>
param(
    [string]$Version = "",
    [string]$IsccPath = "",
    [string]$RevitYear = "2024",
    [string]$SourceDirectory = "",
    [switch]$SkipBuild,
    [switch]$RequireDraco
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. (Join-Path $PSScriptRoot "RevitAddinPaths.ps1")

function Resolve-IsccPath {
    param([string]$ExplicitPath)

    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        if (Test-Path -LiteralPath $ExplicitPath) {
            return (Resolve-Path -LiteralPath $ExplicitPath).Path
        }

        throw "ISCC.exe not found at explicit path: $ExplicitPath"
    }

    $fromPath = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($fromPath -ne $null) {
        return $fromPath.Path
    }

    $candidates = @()
    if ($env:ProgramFiles -and $env:ProgramFiles.Trim().Length -gt 0) {
        $candidates += (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")
    }
    if (${env:ProgramFiles(x86)} -and ${env:ProgramFiles(x86)}.Trim().Length -gt 0) {
        $candidates += (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe")
    }
    if ($env:LOCALAPPDATA -and $env:LOCALAPPDATA.Trim().Length -gt 0) {
        $candidates += (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
    }

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) {
            return $candidate
        }
    }

    return $null
}

function Resolve-VersionFromAssembly {
    param([Parameter(Mandatory = $true)][string]$AssemblyPath)

    # ProductVersion is the build's KanizuVersion (major.minor.build), with any "+<commit>" suffix the SDK adds.
    $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo((Resolve-Path -LiteralPath $AssemblyPath))
    $productVersion = ("" + $info.ProductVersion).Split('+')[0].Trim()
    if ([string]::IsNullOrWhiteSpace($productVersion)) {
        throw "Could not read the product version of $AssemblyPath. Pass -Version <major.minor.build>."
    }

    return $productVersion
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Definition
$distDir = Join-Path $scriptDir "dist"
$outputDir = Join-Path $scriptDir "output"
$issFile = Join-Path $scriptDir "RevitGeoSuite.iss"
$buildReleaseScript = Join-Path $scriptDir "build-release.ps1"

if (-not (Test-Path -LiteralPath $issFile)) {
    throw "Installer script not found: $issFile"
}

if (-not $SkipBuild) {
    if (-not (Test-Path -LiteralPath $buildReleaseScript)) {
        throw "build-release.ps1 not found at $buildReleaseScript"
    }

    Write-Host "Staging add-in payload into install/dist ..." -ForegroundColor Cyan
    $buildReleaseArgs = @{
        RevitYear = $RevitYear
    }

    if (-not [string]::IsNullOrWhiteSpace($SourceDirectory)) {
        $buildReleaseArgs.SourceDirectory = $SourceDirectory
    }

    if ($RequireDraco) {
        $buildReleaseArgs.RequireDraco = $true
    }

    & $buildReleaseScript @buildReleaseArgs
}

Assert-RevitPayloadMatchesYear -SourceDirectory $distDir -RevitYear $RevitYear -RequireYearStamp
$dracoDll = Join-Path $distDir "draco_dec.dll"
$hasDracoDll = (Test-Path -LiteralPath $dracoDll) -and ((Get-Item -LiteralPath $dracoDll).Length -gt 0)
if (-not $hasDracoDll) {
    if ($RequireDraco) {
        throw "Required native library 'draco_dec.dll' is missing from '$distDir'. Build it with ./native/build-draco.ps1 before compiling a release installer."
    }

    Write-Warning "draco_dec.dll is missing from '$distDir'. The installer will build without PLATEAU 3D Tiles Draco decoding support (see native/README.md)."
}
$dracoLicense = Join-Path $distDir "DRACO-LICENSE.txt"
if (($RequireDraco -or $hasDracoDll) -and (-not (Test-Path -LiteralPath $dracoLicense) -or (Get-Item -LiteralPath $dracoLicense).Length -le 0)) {
    throw "Required Google Draco Apache-2.0 license file 'DRACO-LICENSE.txt' is missing from '$distDir'. Run build-release.ps1 before compiling the installer."
}
$payloadDll = Join-Path $distDir "RevitGeoSuite.Shell.dll"

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = Resolve-VersionFromAssembly -AssemblyPath $payloadDll
}

$safeVersion = $Version.Trim()

$versionMarkerPath = Join-Path $distDir "version.txt"
Set-Content -LiteralPath $versionMarkerPath -Value $safeVersion -NoNewline -Encoding UTF8

$iscc = Resolve-IsccPath -ExplicitPath $IsccPath
if ($iscc -eq $null) {
    throw @"
ISCC.exe (Inno Setup Compiler) was not found.
Install Inno Setup 6, or pass -IsccPath "C:\Path\To\ISCC.exe".
"@
}

New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
Write-Host "Compiling installer with Inno Setup..." -ForegroundColor Cyan
Write-Host "  Revit:   $RevitYear" -ForegroundColor DarkGray
Write-Host "  Version: $safeVersion" -ForegroundColor DarkGray
Write-Host "  Marker:  $versionMarkerPath" -ForegroundColor DarkGray
Write-Host "  ISCC:    $iscc" -ForegroundColor DarkGray

$isccArgs = @(
    "/DMyAppVersion=$safeVersion",
    "/DRevitYear=$RevitYear",
    "/DDistDir=$distDir",
    "/DOutputDir=$outputDir"
)
if ($RequireDraco) {
    $isccArgs += "/DRequireDraco=1"
}
$isccArgs += $issFile

& $iscc @isccArgs
if ($LASTEXITCODE -ne 0) {
    throw "Installer compilation failed with exit code $LASTEXITCODE."
}

$expectedPrefix = "KanizuRevit-Setup-$RevitYear-$safeVersion"
$installer = Get-ChildItem -LiteralPath $outputDir -File |
    Where-Object { $_.BaseName -eq $expectedPrefix } |
    Select-Object -First 1

Write-Host ""
if ($installer -ne $null) {
    Write-Host "Installer created:" -ForegroundColor Green
    Write-Host "  $($installer.FullName)" -ForegroundColor Green
}
else {
    Write-Host "Installer build completed. Check output folder:" -ForegroundColor Yellow
    Write-Host "  $outputDir" -ForegroundColor Yellow
}
