<#
.SYNOPSIS
  Fast inner loop: builds the VSIX project and copies the rebuilt assemblies over the ones already installed in
  the experimental instance (see deploy-exp.ps1 for the first, full install).

.DESCRIPTION
  Only valid while the set of MEF exports / pkgdef registrations is unchanged or VS rebuilds its MEF cache from the
  new file timestamps (it does for changed assemblies). When a new package attribute, command or content type is
  added, run deploy-exp.ps1 instead. The experimental instance must be closed.
#>
param(
    [ValidateSet('17', '18')] [string] $VsVersion = '18',
    [string] $RootSuffix = 'Exp',
    [switch] $NoBuild
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$range = "[$VsVersion.0,$([int]$VsVersion + 1).0)"
$instance = & $vswhere -prerelease -products * -version $range -format json | ConvertFrom-Json | Select-Object -First 1
if (-not $instance) { throw "Visual Studio $VsVersion.x is not installed." }
$hive = "$($instance.installationVersion.Split('.')[0]).0_$($instance.instanceId)$RootSuffix"

if (-not $NoBuild) {
    $msbuild = & $vswhere -latest -prerelease -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
    $output = & $msbuild "$root\src\AvaloniaVs.Vsix\AvaloniaVs.Vsix.csproj" /p:Configuration=Debug /v:minimal /nologo 2>&1
    if ($LASTEXITCODE -ne 0) { $output | Select-String 'error' | Select-Object -First 20; throw 'Build failed.' }
}

$installed = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\VisualStudio\$hive\Extensions" -Recurse -Filter AvaloniaVs.Vsix.dll -ErrorAction SilentlyContinue |
    Select-Object -First 1
if (-not $installed) { throw "The extension is not installed in $hive; run deploy-exp.ps1 first." }
$target = $installed.DirectoryName
$bin = "$root\src\AvaloniaVs.Vsix\bin\Debug\net472"
$copied = 0
foreach ($file in Get-ChildItem $bin -File | Where-Object { $_.Extension -in '.dll', '.pdb' -and (Test-Path (Join-Path $target $_.Name)) -or $_.Name -like 'AvaloniaVs.*' -and $_.Extension -in '.dll', '.pdb' }) {
    Copy-Item $file.FullName (Join-Path $target $file.Name) -Force
    $copied++
}
Write-Host "Copied $copied files to $target"

# New or changed MEF exports are only seen after the component cache is rebuilt (VS does that on the next start).
$cache = "$env:LOCALAPPDATA\Microsoft\VisualStudio\$hive\ComponentModelCache"
if (Test-Path $cache) { Remove-Item $cache -Recurse -Force; Write-Host "Cleared the MEF component cache" }
