<#
.SYNOPSIS Устанавливает (или обновляет) AI Telemetry Bridge в версионированный каталог (обёртка над installer.mjs).
 -SourceRoot       корень репозитория (содержит telemetry\bridge, telemetry\schema, telemetry\fixtures)
 -InstallRoot      по умолчанию %LOCALAPPDATA%\DesktopWidgets\bridge
 -Rollback         переключить current на previous (после проверки manifest); discovery.json переписывается под текущую версию
 -RegisterClients  после установки идемпотентно прописать MCP-сервер widgets-bridge в найденных клиентах;
                   без флага конфигурации клиентов не меняются
 -ClientsHomeDir   изоляция (тесты): профиль, в котором ищутся клиенты
 -DryRun           рассчитать план установки/отката и регистрации без записи на диск
#>
[CmdletBinding()]
param(
    [string]$SourceRoot,
    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'DesktopWidgets\bridge'),
    [switch]$Rollback,
    [switch]$RegisterClients,
    [string]$ClientsHomeDir,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot 'installer.mjs'
if (-not (Test-Path -LiteralPath $installer) -and $SourceRoot) {
    $installer = Join-Path $SourceRoot 'telemetry\packaging\installer.mjs'
}
if (-not (Test-Path -LiteralPath $installer)) { throw "installer.mjs not found: $installer" }

$nodeArgs = @($installer, 'install', '--install-root', $InstallRoot, '--packaging-dir', $PSScriptRoot)
if ($SourceRoot) { $nodeArgs += @('--source-root', $SourceRoot) }
if ($Rollback) { $nodeArgs += '--rollback' }
if ($RegisterClients) { $nodeArgs += '--register-clients' }
if ($ClientsHomeDir) { $nodeArgs += @('--clients-home-dir', $ClientsHomeDir) }
if ($DryRun) { $nodeArgs += '--dry-run' }

& node @nodeArgs
exit $LASTEXITCODE
