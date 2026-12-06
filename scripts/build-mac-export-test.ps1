#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppZip,
    [Parameter(Mandatory)][ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$AppSha256,
    [Parameter(Mandatory)][string]$DeskflowDmg,
    [Parameter(Mandatory)][ValidatePattern('^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')][string]$Version,
    [Parameter(Mandatory)][switch]$TestingOnly,
    [switch]$MultiDeviceTesting,
    [switch]$DisplayLinkTesting,
    [switch]$FilelessTesting
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $TestingOnly) { throw 'This script creates an internal test package only.' }
if ($DisplayLinkTesting -and -not $MultiDeviceTesting) { throw 'Display link testing requires the multi-device candidate.' }
if ($FilelessTesting -and ($MultiDeviceTesting -or $DisplayLinkTesting)) { throw 'Fileless testing must be selected independently.' }
$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$outputRoot = Join-Path $root $(if ($FilelessTesting) { '.artifacts/mac-device-export' } elseif ($DisplayLinkTesting) { '.artifacts/mac-display-export' } else { '.artifacts/mac-export' })
foreach ($path in @($root, (Join-Path $root '.artifacts'), $AppZip, $DeskflowDmg)) {
    if (-not (Test-Path -LiteralPath $path) -or ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Missing or linked input: $path" }
}
Import-Module (Join-Path $PSScriptRoot 'BuildArtifactLock.psm1')
$taskLock = Enter-ToolboxBuildLock -ProjectRoot $root
try {
    if ((Test-Path -LiteralPath $outputRoot) -and ((Get-Item -LiteralPath $outputRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Linked output root refused.' }
    if (($DisplayLinkTesting -or $FilelessTesting) -and (Test-Path -LiteralPath $outputRoot) -and @(Get-ChildItem -LiteralPath $outputRoot -Force).Count -ge 2) { throw 'Mac test export retention is full; preserve and review existing outputs.' }
    [void][IO.Directory]::CreateDirectory($outputRoot)
    $output = Join-Path $outputRoot ('test-' + [guid]::NewGuid().ToString('N'))
    $python = (Get-Command python -ErrorAction Stop).Source
    $mode = @()
    if ($MultiDeviceTesting) { $mode += '--multi-device-testing' }
    if ($DisplayLinkTesting) { $mode += '--display-link-testing' }
    if ($FilelessTesting) { $mode += '--fileless-testing' }
    & $python -B (Join-Path $root 'scripts/build-mac-export-test.py') --app-zip $AppZip --app-sha256 $AppSha256 --dmg $DeskflowDmg --output $output --version $Version @mode
    if ($LASTEXITCODE -ne 0) { throw 'Mac test export bundle failed; any partial output was retained.' }
    Write-Output "Internal Mac export bundle: $output"
} finally { Exit-ToolboxBuildLock -Lock $taskLock }
