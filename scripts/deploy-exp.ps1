<#
.SYNOPSIS
  Installs the built VSIX into a Visual Studio experimental instance (rootsuffix Exp) and makes sure the
  package is actually registered.

.DESCRIPTION
  Lessons learned while testing on VS 2026 (18.x):
  - VSIXInstaller must be run from PowerShell/cmd: Git Bash rewrites "/q" into a path ("Q:/").
  - After installing into a fresh or reset experimental hive, VS may report "PkgDef cache is current" and never
    merge the extension's .pkgdef. The MEF parts (the editor margin) still load, but the AsyncPackage is unknown
    (IVsShell.LoadPackage returns E_FAIL), so build/solution events and the options page don't work.
    "devenv /rootsuffix Exp /updateconfiguration" forces the merge.
  - -Reset deletes the experimental hive; use it when the instance gets into a stale state (e.g. a stale MEF cache).

.EXAMPLE
  ./scripts/deploy-exp.ps1 -Reset
  ./scripts/deploy-exp.ps1 -VsVersion 17   # Visual Studio 2022
  ./scripts/deploy-exp.ps1 -VsVersion 17 -RootSuffix AvExp   # a separate experimental hive
#>
param(
    [ValidateSet('17', '18')] [string] $VsVersion = '18',
    [switch] $Reset,
    [string] $RootSuffix = 'Exp',
    [string] $Vsix = (Join-Path $PSScriptRoot '..\src\AvaloniaVs.Vsix\bin\Debug\net472\AvaloniaVs.Vsix.vsix')
)
$ErrorActionPreference = 'Stop'

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$range = "[$VsVersion.0,$([int]$VsVersion + 1).0)"
$instance = & $vswhere -prerelease -products * -version $range -format json | ConvertFrom-Json | Select-Object -First 1
if (-not $instance) { throw "Visual Studio $VsVersion.x is not installed." }
$ide = Join-Path $instance.installationPath 'Common7\IDE'
$hive = "$($instance.installationVersion.Split('.')[0]).0_$($instance.instanceId)$RootSuffix"
Write-Host "Visual Studio $($instance.installationVersion) ($($instance.instanceId)), hive $hive"

$running = Get-CimInstance Win32_Process -Filter "Name='devenv.exe'" |
    Where-Object { $_.ExecutablePath -like "$ide*" -and $_.CommandLine -match "/rootsuffix\s+$RootSuffix(\s|$)" }
if ($running) { throw "Close the experimental instance first (pid $($running.ProcessId -join ', '))." }

if ($Reset) {
    foreach ($dir in "$env:LOCALAPPDATA\Microsoft\VisualStudio\$hive", "$env:APPDATA\Microsoft\VisualStudio\$hive") {
        if (Test-Path $dir) { Remove-Item -Recurse -Force $dir; Write-Host "Removed $dir" }
    }
}

$vsixPath = (Resolve-Path $Vsix).Path
$install = Start-Process (Join-Path $ide 'VSIXInstaller.exe') -Wait -PassThru -ArgumentList @(
    '/q', "/rootSuffix:$RootSuffix", "/instanceIds:$($instance.instanceId)", '/logFile:avaloniavs-deploy.log', "`"$vsixPath`"")
if ($install.ExitCode -ne 0) { throw "VSIXInstaller failed ($($install.ExitCode)); see %TEMP%\avaloniavs-deploy.log" }
Write-Host "Installed $vsixPath"

$update = Start-Process (Join-Path $ide 'devenv.exe') -Wait -PassThru -ArgumentList @('/rootsuffix', $RootSuffix, '/updateconfiguration')
Write-Host "Configuration updated (exit $($update.ExitCode)). Start with: `"$ide\devenv.exe`" /rootsuffix $RootSuffix <solution>"
