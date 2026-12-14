<#
.SYNOPSIS
    Downloads (with pinned SHA-256 verification) Google Draco and builds native draco_dec.dll (x64, /MT).
.DESCRIPTION
    Reproducibly builds native\draco_c_api.cpp against a pinned Google Draco source release archive
    (or a local source tree supplied via -DracoRoot) using the static MSVC runtime (/MT) so
    draco_dec.dll has zero external vcruntime140/msvcp140 DLL dependencies on user machines.
#>
param(
    [string]$DracoRoot = "",
    [string]$OutputPath = "",
    [string]$BuildDirectory = "",
    [string]$WorkDirectory = "",
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [switch]$VerifyStaticRuntime
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$DracoVersion = "1.5.9"
$DracoArchiveUrl = "https://github.com/google/draco/archive/refs/tags/$DracoVersion.zip"
$DracoArchiveSha256 = "EE89F62F688088AF64314BDD81BE9389B8B8B8932C12F2622E2804D248C56378"

function Convert-RvaToFileOffset {
    param(
        [Parameter(Mandatory = $true)][uint32]$Rva,
        [Parameter(Mandatory = $true)][object[]]$Sections
    )

    foreach ($section in $Sections) {
        $span = [Math]::Max([uint32]$section.VirtualSize, [uint32]$section.SizeOfRawData)
        if ($Rva -ge $section.VirtualAddress -and $Rva -lt ($section.VirtualAddress + $span)) {
            return [int]($section.PointerToRawData + ($Rva - $section.VirtualAddress))
        }
    }

    return -1
}

function Read-AsciiZString {
    param(
        [Parameter(Mandatory = $true)][byte[]]$Bytes,
        [Parameter(Mandatory = $true)][int]$Offset
    )

    if ($Offset -lt 0 -or $Offset -ge $Bytes.Length) {
        return ""
    }

    $end = $Offset
    while ($end -lt $Bytes.Length -and $Bytes[$end] -ne 0) {
        $end++
    }

    return [System.Text.Encoding]::ASCII.GetString($Bytes, $Offset, $end - $Offset)
}

function Assert-StaticX64PeRuntime {
    param([Parameter(Mandatory = $true)][string]$DllPath)

    $bytes = [System.IO.File]::ReadAllBytes($DllPath)
    if ($bytes.Length -lt 0x100 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        throw "'$DllPath' is not a valid PE binary (missing MZ header)."
    }

    $peOffset = [System.BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -le 0 -or ($peOffset + 24) -gt $bytes.Length) {
        throw "'$DllPath' has an invalid PE header offset ($peOffset)."
    }

    if ($bytes[$peOffset] -ne 0x50 -or $bytes[$peOffset + 1] -ne 0x45 -or $bytes[$peOffset + 2] -ne 0 -or $bytes[$peOffset + 3] -ne 0) {
        throw "'$DllPath' is missing the PE signature."
    }

    $machine = [System.BitConverter]::ToUInt16($bytes, $peOffset + 4)
    if ($machine -ne 0x8664) {
        throw "'$DllPath' is not an x64 binary (COFF Machine=0x$($machine.ToString('X4')), expected 0x8664)."
    }

    $sectionCount = [System.BitConverter]::ToUInt16($bytes, $peOffset + 6)
    $sizeOfOptionalHeader = [System.BitConverter]::ToUInt16($bytes, $peOffset + 20)
    $optOffset = $peOffset + 24
    $magic = [System.BitConverter]::ToUInt16($bytes, $optOffset)
    if ($magic -ne 0x020B) {
        throw "'$DllPath' is not a PE32+ (64-bit) image (Magic=0x$($magic.ToString('X4')))."
    }

    $sectionTableOffset = $optOffset + $sizeOfOptionalHeader
    $sections = @()
    for ($i = 0; $i -lt $sectionCount; $i++) {
        $entryOffset = $sectionTableOffset + ($i * 40)
        $sections += [pscustomobject]@{
            VirtualSize      = [System.BitConverter]::ToUInt32($bytes, $entryOffset + 8)
            VirtualAddress   = [System.BitConverter]::ToUInt32($bytes, $entryOffset + 12)
            SizeOfRawData    = [System.BitConverter]::ToUInt32($bytes, $entryOffset + 16)
            PointerToRawData = [System.BitConverter]::ToUInt32($bytes, $entryOffset + 20)
        }
    }

    $numDataDirs = [System.BitConverter]::ToUInt32($bytes, $optOffset + 108)
    $imports = New-Object System.Collections.Generic.List[string]
    if ($numDataDirs -gt 1) {
        $importRva = [System.BitConverter]::ToUInt32($bytes, $optOffset + 120)
        if ($importRva -ne 0) {
            $descriptorOffset = Convert-RvaToFileOffset -Rva $importRva -Sections $sections
            if ($descriptorOffset -lt 0) {
                throw "Failed to resolve PE import table RVA 0x$($importRva.ToString('X')) in '$DllPath'."
            }

            while (($descriptorOffset + 20) -le $bytes.Length) {
                $origFirstThunk = [System.BitConverter]::ToUInt32($bytes, $descriptorOffset)
                $nameRva = [System.BitConverter]::ToUInt32($bytes, $descriptorOffset + 12)
                $firstThunk = [System.BitConverter]::ToUInt32($bytes, $descriptorOffset + 16)
                if ($origFirstThunk -eq 0 -and $nameRva -eq 0 -and $firstThunk -eq 0) {
                    break
                }

                if ($nameRva -ne 0) {
                    $nameOffset = Convert-RvaToFileOffset -Rva $nameRva -Sections $sections
                    $dllName = Read-AsciiZString -Bytes $bytes -Offset $nameOffset
                    if (-not [string]::IsNullOrWhiteSpace($dllName)) {
                        $imports.Add($dllName)
                    }
                }

                $descriptorOffset += 20
            }
        }
    }

    Write-Host "PE x64 imports for $(Split-Path -Leaf $DllPath): $($imports -join ', ')" -ForegroundColor DarkGray

    $forbidden = @($imports | Where-Object { $_ -match '^(vcruntime|msvcp|msvcr|concrt|vcomp|ucrtbase|api-ms-win-crt)' })
    if ($forbidden.Count -gt 0) {
        throw "'$DllPath' dynamically imports MSVC runtime DLL(s): $($forbidden -join ', '). Expected static /MT linkage with zero external CRT DLL dependencies."
    }
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Definition
if ([string]::IsNullOrWhiteSpace($BuildDirectory)) {
    $BuildDirectory = Join-Path $scriptDir "build"
}
$buildDirFull = [System.IO.Path]::GetFullPath($BuildDirectory)

if ([string]::IsNullOrWhiteSpace($DracoRoot)) {
    if ([string]::IsNullOrWhiteSpace($WorkDirectory)) {
        $WorkDirectory = Join-Path $buildDirFull "draco-src"
    }
    $workDirFull = [System.IO.Path]::GetFullPath($WorkDirectory)
    New-Item -ItemType Directory -Path $workDirFull -Force | Out-Null

    $archivePath = Join-Path $workDirFull "draco-$DracoVersion.zip"
    $needsDownload = $true
    if (Test-Path -LiteralPath $archivePath) {
        $existingHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
        if ($existingHash -eq $DracoArchiveSha256) {
            $needsDownload = $false
            Write-Host "Using cached Google Draco $DracoVersion archive ($archivePath)." -ForegroundColor Cyan
        }
        else {
            Remove-Item -LiteralPath $archivePath -Force
        }
    }

    if ($needsDownload) {
        Write-Host "Downloading Google Draco $DracoVersion from $DracoArchiveUrl ..." -ForegroundColor Cyan
        $previousProgress = $ProgressPreference
        $ProgressPreference = "SilentlyContinue"
        try {
            if ($PSVersionTable.PSEdition -eq "Desktop") {
                [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12
            }
            Invoke-WebRequest -Uri $DracoArchiveUrl -OutFile $archivePath -UseBasicParsing
        }
        finally {
            $ProgressPreference = $previousProgress
        }
        $actualHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
        if ($actualHash -ne $DracoArchiveSha256) {
            Remove-Item -LiteralPath $archivePath -Force -ErrorAction SilentlyContinue
            throw "Google Draco $DracoVersion archive SHA-256 mismatch. Expected $DracoArchiveSha256, got $actualHash."
        }
        Write-Host "Verified Google Draco $DracoVersion SHA-256: $actualHash" -ForegroundColor Green
    }

    $extractRoot = Join-Path $workDirFull "extracted"
    if (Test-Path -LiteralPath $extractRoot) {
        Remove-Item -LiteralPath $extractRoot -Recurse -Force
    }
    New-Item -ItemType Directory -Path $extractRoot -Force | Out-Null

    Write-Host "Extracting verified Google Draco $DracoVersion archive to $extractRoot ..." -ForegroundColor Cyan
    $previousProgress = $ProgressPreference
    $ProgressPreference = "SilentlyContinue"
    try {
        Expand-Archive -LiteralPath $archivePath -DestinationPath $extractRoot -Force
    }
    finally {
        $ProgressPreference = $previousProgress
    }

    $extractedDir = Join-Path $extractRoot "draco-$DracoVersion"
    $extractedCmake = Join-Path $extractedDir "CMakeLists.txt"
    if (-not (Test-Path -LiteralPath $extractedCmake)) {
        throw "Extracted Draco source tree did not contain expected CMakeLists.txt at $extractedCmake."
    }

    $DracoRoot = $extractedDir
}

$dracoRootFull = [System.IO.Path]::GetFullPath($DracoRoot)
if (-not (Test-Path -LiteralPath (Join-Path $dracoRootFull "CMakeLists.txt"))) {
    throw "DracoRoot '$dracoRootFull' does not contain CMakeLists.txt."
}

$cmakeCmd = Get-Command cmake -ErrorAction SilentlyContinue
if ($null -eq $cmakeCmd) {
    throw "cmake was not found on PATH. Install CMake 3.16+ (or the Visual Studio C++ CMake tools) and retry."
}

Write-Host "Configuring draco_dec (x64, static MSVC runtime) ..." -ForegroundColor Cyan
Write-Host "  DracoRoot:      $dracoRootFull" -ForegroundColor DarkGray
Write-Host "  BuildDirectory: $buildDirFull" -ForegroundColor DarkGray

& $cmakeCmd.Source -S $scriptDir -B $buildDirFull -A x64 "-DDRACO_ROOT=$dracoRootFull"
if ($LASTEXITCODE -ne 0) {
    throw "CMake configure failed with exit code $LASTEXITCODE."
}

Write-Host "Building target draco_dec ($Configuration) ..." -ForegroundColor Cyan
& $cmakeCmd.Source --build $buildDirFull --config $Configuration --target draco_dec --parallel
if ($LASTEXITCODE -ne 0) {
    throw "CMake build failed with exit code $LASTEXITCODE."
}

$builtDll = Join-Path (Join-Path $buildDirFull $Configuration) "draco_dec.dll"
if (-not (Test-Path -LiteralPath $builtDll)) {
    throw "Expected compiled DLL not found at $builtDll."
}

if ($VerifyStaticRuntime -or $Configuration -eq "Release") {
    Assert-StaticX64PeRuntime -DllPath $builtDll
}

$finalDll = $builtDll
if (-not [string]::IsNullOrWhiteSpace($OutputPath)) {
    $resolvedOutput = $OutputPath
    if ($resolvedOutput.EndsWith("\") -or $resolvedOutput.EndsWith("/") -or (Test-Path -LiteralPath $resolvedOutput -PathType Container)) {
        $resolvedOutput = Join-Path $resolvedOutput "draco_dec.dll"
    }

    $resolvedOutputFull = [System.IO.Path]::GetFullPath($resolvedOutput)
    $parentDir = Split-Path -Path $resolvedOutputFull -Parent
    if (-not [string]::IsNullOrWhiteSpace($parentDir)) {
        New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
    }

    Copy-Item -LiteralPath $builtDll -Destination $resolvedOutputFull -Force
    $finalDll = $resolvedOutputFull
}

$dllHash = (Get-FileHash -LiteralPath $finalDll -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host ""
Write-Host "Built draco_dec.dll successfully:" -ForegroundColor Green
Write-Host "  Path:   $finalDll" -ForegroundColor Green
Write-Host "  SHA256: $dllHash" -ForegroundColor Green
