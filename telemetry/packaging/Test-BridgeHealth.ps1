[CmdletBinding()]
param(
    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'DesktopWidgets\bridge'),
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot 'installer.mjs'
if (-not (Test-Path -LiteralPath $installer)) { throw "installer.mjs not found: $installer" }

$nodeArgs = @($installer, 'health', '--install-root', $InstallRoot)
if ($DryRun) { $nodeArgs += '--dry-run' }

& node @nodeArgs
exit $LASTEXITCODE
