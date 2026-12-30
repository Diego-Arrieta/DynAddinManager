<#
.SYNOPSIS
    Builds, installs, or uninstalls DynAddinManager for Dynamo 3.7 (Civil 3D 2026, Dynamo Core/Sandbox, Revit 2026).
.PARAMETER Target
    Host target(s): All, Civil3D, Core, or Revit.
.PARAMETER Configuration
    MSBuild configuration (Release or Debug). Default: Release.
.PARAMETER SkipBuild
    Skip dotnet build and use the existing artifacts\DynAddinManager folder.
.PARAMETER Uninstall
    Remove DynAddinManager from the selected target package folders.
.PARAMETER WhatIf
    Preview actions without modifying files.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [ValidateSet("All", "Civil3D", "Core", "Revit")]
    [string]$Target = "All",

    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",

    [switch]$SkipBuild,
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repoRoot "DynAddinManager.slnx"
$artifactPath = Join-Path $repoRoot "artifacts\DynAddinManager"

$appData = [Environment]::GetFolderPath("ApplicationData")
$destinations = @()

if ($Target -eq "All" -or $Target -eq "Civil3D") {
    $destinations += @{
        Name = "Civil 3D 2026 (Dynamo 3.7)"
        Parent = Join-Path $appData "Autodesk\C3D 2026\Dynamo\3.7\packages"
        Path = Join-Path $appData "Autodesk\C3D 2026\Dynamo\3.7\packages\DynAddinManager"
    }
}
if ($Target -eq "All" -or $Target -eq "Core") {
    $destinations += @{
        Name = "Dynamo Core / Sandbox 3.7"
        Parent = Join-Path $appData "Dynamo\Dynamo Core\3.7\packages"
        Path = Join-Path $appData "Dynamo\Dynamo Core\3.7\packages\DynAddinManager"
    }
}
if ($Target -eq "All" -or $Target -eq "Revit") {
    $destinations += @{
        Name = "Revit 2026 (Dynamo 3.7)"
        Parent = Join-Path $appData "Dynamo\Dynamo Revit\3.7\packages"
        Path = Join-Path $appData "Dynamo\Dynamo Revit\3.7\packages\DynAddinManager"
    }
}

if ($Uninstall) {
    foreach ($dest in $destinations) {
        if (Test-Path $dest.Path) {
            if ($PSCmdlet.ShouldProcess($dest.Path, "Remove DynAddinManager package")) {
                Remove-Item -Path $dest.Path -Recurse -Force
                Write-Host "Removed from $($dest.Name): $($dest.Path)" -ForegroundColor Yellow
            }
        } else {
            Write-Host "Not installed in $($dest.Name)." -ForegroundColor DarkGray
        }
    }
    exit 0
}

if (-not $SkipBuild) {
    if ($PSCmdlet.ShouldProcess($solutionPath, "dotnet build -c $Configuration")) {
        Write-Host "Building DynAddinManager ($Configuration)..." -ForegroundColor Cyan
        & dotnet build $solutionPath -c $Configuration
        if ($LASTEXITCODE -ne 0) {
            throw "Build failed with exit code $LASTEXITCODE."
        }
    }
}

if (-not $WhatIfPreference -and -not (Test-Path $artifactPath)) {
    throw "Artifact folder not found: $artifactPath"
}

foreach ($dest in $destinations) {
    $hostBase = Split-Path -Parent $dest.Parent
    if ($Target -eq "All" -and -not (Test-Path $hostBase)) {
        Write-Host "Skipping $($dest.Name) (Dynamo profile folder not found: $hostBase)." -ForegroundColor DarkGray
        continue
    }

    if ($PSCmdlet.ShouldProcess($dest.Path, "Install DynAddinManager from $artifactPath")) {
        if (-not (Test-Path $dest.Parent)) {
            New-Item -ItemType Directory -Path $dest.Parent -Force | Out-Null
        }
        if (Test-Path $dest.Path) {
            Remove-Item -Path $dest.Path -Recurse -Force
        }
        Copy-Item -Path $artifactPath -Destination $dest.Path -Recurse -Force
        Write-Host "Installed to $($dest.Name): $($dest.Path)" -ForegroundColor Green
    }
}
