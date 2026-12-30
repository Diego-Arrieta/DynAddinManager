<#
.SYNOPSIS
    Builds DynAddinManager in Release mode and packages artifacts\DynAddinManager into a release ZIP
    ready to unzip into any Dynamo 3.x packages directory.
.PARAMETER Version
    Version string embedded in the ZIP filename. Default: 0.1.0.
.PARAMETER SkipBuild
    Skip dotnet build and package the existing artifacts\DynAddinManager folder.
#>
[CmdletBinding()]
param(
    [string]$Version = "0.1.0",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repoRoot "DynAddinManager.slnx"
$artifactRoot = Join-Path $repoRoot "artifacts"
$packageDir = Join-Path $artifactRoot "DynAddinManager"
$zipPath = Join-Path $artifactRoot "DynAddinManager-v$Version-Dynamo3x.zip"

if (-not $SkipBuild) {
    Write-Host "Building DynAddinManager (Release, net8.0-windows)..." -ForegroundColor Cyan
    & dotnet build $solutionPath -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed with exit code $LASTEXITCODE."
    }
}

if (-not (Test-Path $packageDir)) {
    throw "Staged package directory not found: $packageDir"
}

if (Test-Path $zipPath) {
    Remove-Item -Path $zipPath -Force
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    $files = Get-ChildItem -Path $packageDir -File -Recurse | Sort-Object FullName
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($packageDir.Length).TrimStart('\', '/')
        $entryName = ("DynAddinManager/" + $relative).Replace('\', '/')
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip,
            $file.FullName,
            $entryName,
            [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally {
    $zip.Dispose()
}

Write-Host "Created release package: $zipPath" -ForegroundColor Green
