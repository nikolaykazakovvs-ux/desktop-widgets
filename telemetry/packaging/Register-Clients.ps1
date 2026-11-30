<#
.SYNOPSIS Идемпотентно прописывает (или снимает) MCP-сервер widgets-bridge в конфигурациях клиентов агентов (обёртка над installer.mjs).
 Клиенты (адаптеры): claude-code (~\.claude.json, mcpServers), codex (~\.codex\config.toml, [mcp_servers.widgets-bridge]),
 kimi-code (~\.kimi-code\mcp.json, mcpServers), antigravity (~\.gemini\config\mcp_config.json, mcpServers),
 gemini-cli (unsupported). Клиент без конфигурации получает статус not_found, файлы для него не создаются.
 -InstallRoot            каталог установки Bridge (по умолчанию %LOCALAPPDATA%\DesktopWidgets\bridge)
 -Remove                 снять регистрацию: удаляется только запись widgets-bridge, указывающая на лаунчер этой установки
 -IncludeOtherInstalls   с -Remove: удалить запись widgets-bridge независимо от того, на какую установку она указывает
 -Clients <id,...>       ограничить список клиентов
 -HomeDir <abs>          изоляция (тесты): профиль, из которого берутся все пути клиентов
 -WhatIf / -DryRun       показать план (в отчёте статус "что произошло бы", applied=false), ничего не писать
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'DesktopWidgets\bridge'),
    [switch]$Remove,
    [switch]$IncludeOtherInstalls,
    [string[]]$Clients,
    [string]$HomeDir,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot 'installer.mjs'
if (-not (Test-Path -LiteralPath $installer)) { throw "installer.mjs not found: $installer" }

$nodeArgs = @($installer, 'register', '--install-root', $InstallRoot)
if ($Remove) { $nodeArgs += '--remove' }
if ($IncludeOtherInstalls) { $nodeArgs += '--include-other-installs' }
if ($Clients -and $Clients.Count -gt 0) { $nodeArgs += @('--clients', ($Clients -join ',')) }
if ($HomeDir) { $nodeArgs += @('--home-dir', $HomeDir) }
if ($WhatIfPreference) { $nodeArgs += '--what-if' }
if ($DryRun) { $nodeArgs += '--dry-run' }

& node @nodeArgs
exit $LASTEXITCODE
