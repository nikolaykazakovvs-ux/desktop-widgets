<#
.SYNOPSIS Удаляет лаунчеры, current.json и версионные каталоги Bridge (обёртка над installer.mjs).
 Каталог версии, занятый процессом (IOException/UnauthorizedAccess), не форсируется: статус deferred.
 -KeepVersion <id,...>  не удалять указанные версии. Процессы не останавливаются.
 -KeepRegistration      не снимать регистрацию widgets-bridge в клиентах (по умолчанию снимается запись, указывающая на
                        лаунчер этой установки; чужие записи и записи другой установки не трогаются);
                        при ошибке снятия регистрации остальное удаляется, отчёт получает partial=true, код возврата 1
 -ClientsHomeDir <abs>  изоляция (тесты): профиль, в котором ищутся клиенты
 -DryRun                рассчитать план удаления без изменений на диске
#>
[CmdletBinding()]
param(
    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'DesktopWidgets\bridge'),
    [string[]]$KeepVersion = @(),
    [switch]$KeepRegistration,
    [string]$ClientsHomeDir,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot 'installer.mjs'
if (-not (Test-Path -LiteralPath $installer)) { throw "installer.mjs not found: $installer" }

$nodeArgs = @($installer, 'uninstall', '--install-root', $InstallRoot)
if ($KeepVersion -and $KeepVersion.Count -gt 0) { $nodeArgs += @('--keep-version', ($KeepVersion -join ',')) }
if ($KeepRegistration) { $nodeArgs += '--keep-registration' }
if ($ClientsHomeDir) { $nodeArgs += @('--clients-home-dir', $ClientsHomeDir) }
if ($DryRun) { $nodeArgs += '--dry-run' }

& node @nodeArgs
exit $LASTEXITCODE
