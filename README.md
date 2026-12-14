# Desktop Widgets

[Русский](README.ru.md) · [Project page](https://nikolaykazakovvs-ux.github.io/desktop-widgets/) · [AI Limits guide](xplat/README.md) · [Release v0.5.1](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/tag/v0.5.1)

**AI Limits** shows subscription usage, resets, credits and Codex token activity on Windows and macOS. **System Resources** is a separate Windows widget for hardware readings and network history. Both have a Russian-language interface.

## Download and run

AI Limits v0.5.1 is out for Windows and macOS: Claude Code verifies observation timestamps against local CLI cache metadata when matching, so Widgets Bridge receives confirmed Claude quotas; the widget also connects installed, signed-in provider CLIs by itself and keeps the flat 1.1 menu. Installed 0.4.0 and 0.5.0 editions offer the update by themselves. AI Limits includes the .NET runtime and updates itself from inside the application. Choose the archive for your machine and extract it.

| Application | Download | Start |
| --- | --- | --- |
| AI Limits v0.5.1 | [Windows x64](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/download/v0.5.1/Limits-win-x64.zip) | Extract **all** files into a permanent folder and open `LimitsXplat.exe`. For an existing classic WPF installation, see the migration instructions below before the first launch. |
| AI Limits v0.5.1 | [macOS · Apple Silicon](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/download/v0.5.1/Limits-osx-arm64.zip) | Move `Лимиты.app` to Applications and open it in Finder. |
| AI Limits v0.5.1 | [macOS · Intel](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/download/v0.5.1/Limits-osx-x64.zip) | Move `Лимиты.app` to Applications and open it in Finder. |

The Mac bundles carry an ad hoc signature and have no Apple notarization. The Windows executable is unsigned. Checksums are in `SHA256SUMS.txt` on the [v0.5.1 release](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/tag/v0.5.1). Run the Mac app from Applications, not from Downloads: an update from a translocated app is refused.

The classic WPF editions require Windows 10/11 x64 and .NET Framework 4.8.

| Application | Download | Start |
| --- | --- | --- |
| System Resources 1.1.1 | [Windows installer](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/download/v0.1.1/ResourcesWidgetSetup-1.1.1-x64.exe) | Open the installer; it shows the card after installation |
| System Resources 1.1.1 | [Portable ZIP](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/download/v0.1.1/ResourcesWidget-1.1.1-win-x64.zip) | Extract to a writable folder and open ResourcesWidget.exe |
| AI Limits 1.1.0 | [ZIP (v0.2.0)](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/download/v0.2.0/LimitsWidget-1.1.0-win-x64.zip) | Extract to a writable folder (or update via `update-limits-widget.ps1`), open LimitsWidget.exe, then enable the sources you need |

[AI Limits v0.2.0 release notes and SHA-256 checksums](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/tag/v0.2.0) · [System Resources v0.1.1 release notes and SHA-256 checksums](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/tag/v0.1.1). Applications and installer are unsigned; Windows may warn about an unknown publisher. Follow your organisation's policies on managed computers.

The resources installer installs for the current user into a new/empty dedicated folder or a verified existing installation, adds shortcuts and an uninstall entry, and preserves configuration and window state on upgrade. **Startup and the local temperature sensor are opt-in.** Uninstall removes known application binaries while preserving settings, network history and unrelated files.

The optional checkbox “Локальный датчик температуры процессора (с драйвером PawnIO)” installs a separate local helper with normal Windows administrator approval. It can also be added later through “Установить локальный датчик температуры…” in the tray menu. The main widget runs as a regular user. The helper reads CPU sensors directly through the LibreHardwareMonitor library and exports a protected local file; it opens no network listener and starts no web server. Existing external LibreHardwareMonitor installations are left untouched. Widget uninstall offers helper removal separately; the shared PawnIO driver is retained. [Design and verification boundaries](docs/sensor-security.md).

In the classic WPF editions, click the tray icon to show or hide a card. Default hotkeys: **Ctrl+Alt+R** for resources, **Ctrl+Alt+L** for limits. Tray menus offer themes, scale, opacity, pinning, startup and exit. First launch does not automatically enable Windows startup or change tray icon visibility. Data is stored beside the application, so ZIP distributions need a writable folder. Another copy may show an already-running instance of the same widget.

## System Resources

For work and home computers, including investigating bottlenecks on older PCs:

- **CPU:** overall and per-logical-processor activity, history, frequency, temperature when a sensor is available, process/thread counts.
- **Memory:** used, available, committed and cached.
- **GPU:** load, video memory and available temperature, power, clock and fan readings.
- **Disks:** used/free capacity, reads/writes per drive and combined totals.
- **Processes:** leading CPU or memory users, grouped by executable name.
- **Network:** current speed, peaks, ping, link speed, daily traffic and connection events.

[![System Resources: actual application card](docs/images/resources-card.png)](docs/images/resources-card.png)

Actual application interface and system readings; additional sensors depend on hardware and configuration. Click for full size.

### Network journal

Click the peaks in the card to open daily history. Each day shows a short-interval peak, the highest one-minute average, timestamps, percentage of configured capacity, traffic and average latency. Open a day for minute-by-minute speed and router/external-host ping graphs, losses, observed time and events:

- adapter link-speed changes, such as 1 Gbps to 100 Mbps;
- adapter disconnects;
- repeated external-host nonresponses, compared with router replies;
- sustained high latency.

| Daily journal | Day details |
| --- | --- |
| [![Network journal](docs/images/network-journal.png)](docs/images/network-journal.png) | [![Day details](docs/images/network-day.png)](docs/images/network-day.png) |

Actual application interface; controlled, anonymised demo data. Local network-log files contain daily summaries, minute CSV files and events, retained for up to 400 days.

**Measurement boundaries.** The journal observes this computer while the widget runs, including local network traffic; it does not meter every device at home. The short peak depends on the sampling interval (about one second by default); the minute peak uses a rolling average of approximately 60 seconds. Capacity percentage uses the configured plan speed or adapter link speed, not a test of available Internet bandwidth. It helps describe observed load but cannot alone determine the right Internet plan.

External ping defaults to **1.1.1.1**, the router is discovered automatically, and the interval is two seconds. Empty pingHost disables probes. Internet Control Message Protocol (ICMP) replies can be filtered or rate-limited. Router/external comparisons help investigation but do not conclusively identify the provider, router or cable as the cause.

GPU readings use NVIDIA's driver interface and Windows Display Driver Model (WDDM) statistics. CPU temperature can come from the opt-in local helper. Its file is accepted only with valid data no older than five seconds; otherwise temperature remains unavailable or another available source is used.

Existing HWiNFO, AIDA64, Core Temp and LibreHardwareMonitor integrations remain available. A separate HTTP client can read an independently configured external LibreHardwareMonitor at 127.0.0.1:8085; it never starts or configures that server. The bundled local helper does not use HTTP. Empty lhmUrl disables only external LibreHardwareMonitor polling. Sensor availability depends on hardware and driver support.

The WDDM path has been checked on an NVIDIA RTX 3070; AMD and Intel have not been separately tested on real hardware. There is no verified older-PC compatibility or overhead matrix. Assess the widget and optional helper on the intended computer. [Comparison with other tools](docs/comparison.md).

On 18 October 2026, the optional helper was installed on a real Windows host using ordinary administrator consent and an already installed shared PawnIO driver. A normal user read a real CPU temperature from the native local source; writes to the helper, library and snapshot were denied. The helper had no TCP/UDP endpoints. The native source expired after stopping it; restart, upgrade and removal passed while external LibreHardwareMonitor and the shared driver remained intact. A fresh driver installation and a clean-machine hardware matrix were not tested.

### Connection, provider and speed test · source 1.2.0

Version 1.2.0 exists only in the source for now; it has not been released.

- The Network header shows the connection type and link speed: cable, Wi-Fi, phone hotspot, USB modem, cellular modem or Bluetooth, plus a VPN running over the physical link. The type comes from Windows adapter data: interface type, NDIS physical medium, PCI/USB bus, Wi-Fi network name and gateway.
- The highest link speed is tracked per adapter, so switching to a modem no longer looks like a cable fault; the warning appears only when the same wired port drops its speed. The journal's channel percentage uses that day's adapter speed and never exceeds 100 %.
- Journal: adjacent ping spikes merge into one episode (three probes in a row, gaps under 30 seconds), slow pings during an outage are not counted, and waking from sleep is not an outage. The journal header shows outages and ping slowdowns separately.
- The "⚡ Замер" button runs a multi-stream test against speed.cloudflare.com on demand: download, upload, ping and jitter; "✕ Стоп" cancels it immediately. A test uses a noticeable amount of traffic, and the result shows how much; keep that in mind on a metered connection.
- The provider is looked up in the background (not by the speed-test button): at start when state.json has none yet, whenever the route changes (adapter, router address, VPN or, for Wi-Fi, network name), and again every 6 hours while the route stays the same. ipwho.is is queried over HTTPS; if it fails, ip-api.com (unencrypted HTTP) and api.ip.sb are tried. ip-api.com is also queried over HTTP on every Wi-Fi route (mobile-network check) and whenever the provider is Vodafone or lifecell. These services see your public IP address; it is never written to disk. Windowless modes (`--dump`, `--render`) make no lookups and write nothing to state.json. There is no setting to turn the provider lookup off yet.
- What is written to disk: `state.json` (card settings, provider name, autonomous system number (ASN), country, mobile flag and lookup time; the route key `ispSignature` — adapter GUID, the router's local IPv4 address, VPN name and a hash of the Wi-Fi name, not the name itself; the last two connections with label, speed and key; the last speed-test result) and `network-log` (`days.json` for up to 400 days with daily peaks, traffic totals, adapter names, outage counters, `isp` and `ispRouteSignature`; `events.csv`; minute CSV files). The `--dump` export contains the provider, ASN, country, adapter description, router address, VPN name and memory-module part number; share it with care.
- The memory section shows module type, speed and size (WMI) and timings when HWiNFO or LibreHardwareMonitor provide them.
- `windows\resources-widget\tools\Sanitize-NetworkLog.ps1 <network-log folder>` cleans a journal written by earlier versions once: it first makes a backup with SHA-256 checksums, then (1) removes counter spikes above the link speed from the minute CSV files and days.json, clamps one-second timer jitter and subtracts the removed traffic from daily totals, (2) rebuilds adapter attributes in days.json (peak channel, link minimum and maximum, transport kind), (3) removes high-ping events that overlap an outage, disconnect or resume, (4) merges fragmented events of the same kind with gaps of 30 seconds or less (high ping, outages, disconnects; the threshold in the merged high-ping text is taken from the source events) and (5) recalculates the daily counters from the cleaned events. Network drops of one hour or more are **not** rewritten as sleep by default, because duration alone cannot tell sleep from a real outage; the `-ConvertLongDownsToResume` switch does that explicitly and also recalculates the disconnect counter. Running it again changes nothing. Run it while the widget is closed. The script is in the repository only; it is not in the release ZIP or the installer.

## AI Limits

### Windows and macOS · v0.5.1

On first start the widget finds installed provider CLIs that are already signed in and connects them automatically. **«Подключения и подписки…»** (Connections) shows each provider's status and offers sign-in, a CLI path picker and a rescan. Kimi reads the **Kimi Code CLI** session. If the card shows «Войти в Kimi Code», use that button to sign in.

The header switches between **tabs** (one card at a time) and a **feed** of separate cards. Hovering over the tray or menu bar icon opens a second view while the desktop widget keeps its position, selection and visibility. Codex displays seven-day account activity and available free resets when reported. Viewing the reset count is read-only.

![Actual macOS tabs with GPT / Codex selected, displaying fixture data](docs/images/limits-tabs-fixture.png)

**Updating.** Versions 0.3.x had no in-app update, so install the current version once by hand: on Windows exit the widget with «Завершить работу» and extract the new archive over the old folder or into a new one; on macOS exit it and replace `Лимиты.app` in Applications. Settings stay in the profile folder. From then on open **«Обновления»** in the tray or menu-bar menu, or in the card menu «⋯»:

- **«Проверить обновления»** and **«Установить обновление»** look for and install a newer stable release of the repository;
- **«Обновить из архива…»** installs a local ZIP (put `release-manifest.json` or `SHA256SUMS.txt` next to it, otherwise the SHA-256 is shown for confirmation); the command-line equivalent is `--apply-update-zip <archive>` with `--sha256 <hash>` when no such file is present;
- **«Проверять обновления»** is on by default: the first background check runs three minutes after launch and then at most once a day, and it only notifies;
- **«Устанавливать обновления автоматически»** is **off by default**; when enabled it installs only while the card is hidden and you are idle.

Integrity is verified by SHA-256 only. The new build must pass an isolated self-test before it replaces the old one, and a failed start rolls back to the previous version. [Update details](xplat/README.md#обновление).

**Migrating from the classic WPF edition (Windows).** Exit the classic widget with «Выход», then run the following command from the extracted folder of the new edition **before its first launch**. Replace the path with the folder that holds the classic `config.json` or `state.json`.

```powershell
.\LimitsXplat.exe --import-wpf-settings "<classic widget folder>"
```

Import copies the supported settings (position, theme, card order, refresh interval, hotkey, sources and their parameters) into the new profile and opens the new widget. The original WPF files stay in place; cached observations and credentials are not copied. The command exits with code **2** and overwrites nothing if an instance already runs with that profile, if the new `state.json` already exists, or if the folder has no WPF settings. The two editions keep separate autostart entries (turn the classic one off in its menu). Both publish the quota snapshot to the same file, so the Widgets Bridge keeps reading it. [Migration guide](xplat/README.md#переход-с-классического-виджета) · [Cross-platform guide](xplat/README.md) · [Platform and verification details](docs/limits-widget-parity.md).

### Classic Windows WPF edition · 1.1.0 (v0.2.0)

Claude Code, Kimi Code, Antigravity and GPT / Codex in one card: available usage windows, reset times, credits, extra usage and 7-day Codex token activity when a source returns them. Each provider header displays the service icon and title, a subscription badge with provenance tooltip (`manual > confirmed provider field > unknown`), separate quota (`url`) and verified account/billing (`profileUrl`) links with copy support, and observation status/time. A failed refresh retains a previous valid snapshot marked stale (`lastGood` is tracked separately from `latestAttempt`). Missing data is never interpreted as zero usage.

[![AI Limits: actual application with test data](docs/images/limits-card.png)](docs/images/limits-card.png)

Actual application interface; demo data. No personal account snapshot is shown.

**All providers are disabled by default**, including when configuration is absent. Enabled providers refresh automatically (default 300 seconds, minimum 60) and publish results to the card and local telemetry as each provider completes. Sign in through the installed provider application or command-line interface (CLI), then enable the required sources via the native **“Подписки…” (Subscriptions)** dialog in the menu or `services.<provider>.enabled` in local `config.json`. An optional `command` field selects the installed CLI. Do not put credentials in configuration. See the [AI Limits 1.1 guide and reversible update instructions](docs/limits-widget.md).

| Provider | Implemented source, plan provenance and links |
| --- | --- |
| Claude Code | Installed `claude` CLI: streaming `get_usage` request with `/usage` fallback. If CLI authentication is missing, may read the Claude desktop application's local usage cache. Model-scoped weekly windows keep confirmed adapter pool identity; missing `utilization` stays unknown rather than `0%`. Default links: usage `https://claude.ai/settings/usage`, billing `https://claude.ai/settings/billing`. Plan label is manual unless a confirmed provider field is present. |
| GPT / Codex | `codex app-server`: subscription windows via `account/rateLimits/read` (including automatic `planType` when reported) and optional account-wide 7-day token activity via `account/usage/read` on the same process (daily buckets plus expandable `lifetimeTokens`, `peakDailyTokens`, `currentStreakDays`, `longestStreakDays`, `longestRunningTurnSec`, kept separate from quota telemetry). Default links: usage `https://chatgpt.com/codex/settings/usage`, account `https://chatgpt.com/#settings/Account`. |
| Antigravity | `agy /usage` for quota windows and decoupled `/credits` check (separate 15-minute cache and 10-second timeout). Default subscriptions link: `https://myaccount.google.com/payments-and-subscriptions`. Plan label is manual unless a confirmed provider field is present. |
| Kimi Code | Probes live local loopback servers from Kimi's instance registry first, with bounded fallback across candidates. When enabled and no usable server responds, can start an owned headless `kimi web --no-open` server without a browser or console window (foreign servers are never stopped; the widget's own server tree stops on widget exit). `userLevelName` is shown as level, not payment proof. Enabling `allowLocalTokens` permits an opt-in OAuth access-token fallback to `baseUrl`; native `kimi` owns authentication and token renewal. |

`allowLocalTokens` controls only Kimi's direct fallback, not all authentication access. It is disabled (`false`) in the distribution. Do not use an untrusted `baseUrl`: the direct fallback sends its bearer token there. For existing installations, `scripts/update-limits-widget.ps1` (also bundled in the ZIP) validates archive SHA-256 (`-ExpectedPackageSha256` or adjacent `SHA256SUMS.txt`), `package-manifest.json` and per-file SHA-256 checksums before mutation, requests graceful-only shutdown of the exact target `LimitsWidget.exe` (aborting before mutation if graceful exit cannot be confirmed, without forced kills or touching foreign processes), preserves `config.json` and `state.json` (including unknown fields), safely archives legacy `src/` and `build.ps1`, and supports `-DryRun` and `-RollbackFromBackup`. Provider application compatibility can change; this is an independent project.

## Data and privacy

AI Limits v0.4.0 and later write `quotas-snapshot.json` (contract 1.0.0, same observations as the cards) to the canonical telemetry directory that the classic widget uses, with the same `source_id` (`limits-widget`): `%LOCALAPPDATA%\DesktopWidgets\telemetry\quotas-snapshot.json` on Windows and `~/Library/Application Support/DesktopWidgets/telemetry/quotas-snapshot.json` on macOS. Only one widget writes at a time; the other waits. Settings, `widget.log` and the update log (`updates/update.log`) are kept in the separate profile `<Root>/limits-xplat`. Claude Code verifies observation time from local CLI cache metadata when matching; any provider value without a confirmed observation time remains unknown in quota telemetry. [Snapshot details](xplat/README.md#снимок-квот).

The classic WPF editions store settings and journals beside the applications. AI Limits 1.1.0 also publishes a private `%LOCALAPPDATA%\DesktopWidgets\telemetry\quotas-snapshot.json` (contract 1.0.0, current user only); the Resources source on `main` adds `hardware-snapshot.json` there, which the released Resources 1.1.1 does not include yet. Resources probes its configured ping host, reads the protected local sensor file and can query independently configured external sensors; the 1.2.0 source also contacts provider lookup services and, when you press the speed test button, speed.cloudflare.com; limits queries explicitly enabled sources. Exports can include device/process/adapter names, paths and activity history. Inspect and redact before sharing. Personal configuration, account data and logs are excluded from the repository and public archives.

The project page is static HTML, without analytics, account queries or external fonts. The screenshots show the actual applications with real system readings for Resources and controlled demo data for network history and AI Limits.

## Widgets Bridge

The Windows WPF producers and AI Limits 0.4.0 and later (Windows and macOS) publish private local snapshots in the canonical `<Root>/telemetry` directory (`%LOCALAPPDATA%\DesktopWidgets\telemetry` on Windows, `~/Library/Application Support/DesktopWidgets/telemetry` on macOS; contract 1.0.0; the optional `api_limits` extension is described in the contract documents). **Widgets Bridge** (`widgets-bridge`, source in `telemetry/`) reads these snapshots, checks the contract and freshness, and gives verified facts to AI agents through the command line (`widgets-bridge facts --json`) or MCP (Model Context Protocol). It only reads published snapshots: it does not query providers or the system and does not choose executors. It is installed from `telemetry/packaging` (`Install-Bridge.ps1`; the optional `-RegisterClients` flag adds the MCP server to detected clients: Claude Code, Codex, Kimi Code, Antigravity); see the [installation guide](docs/ai-telemetry-installation.md) for supported platforms and verification. It is not part of the prebuilt releases yet; installation has been verified in an isolated directory only.

## Developers

The cross-platform Limits application uses Avalonia and .NET 10. Both desktop implementations compile provider parsing and menu definitions from `shared/`. [Build and test the Avalonia edition](xplat/README.md#сборка-и-проверка).

WPF sources are in `windows/resources-widget` and `windows/limits-widget`. docs is a standalone GitHub Pages site, without a build step. Builds require Windows PowerShell and the .NET Framework 4.8 compiler; no separate .NET SDK is required.

Run in Windows PowerShell from the repository root; intended for developers or the Codex agent:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\resources-widget\build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\limits-widget\build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\resources-widget\installer\build-setup.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-limits-release.ps1 -OutputDirectory .\artifacts\limits-release
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test-limits-release.ps1 -ArtifactsDirectory .\artifacts\limits-release -ResultsDirectory .\artifacts\limits-test-results
```

Application build scripts do not stop a running widget or overwrite existing config.json. Building the installer with its helper requires pinned LibreHardwareMonitor dependencies and the official signed PawnIO installer; preserve their checksums and redistribution notices. Do not query personal accounts during ordinary automated checks. Repository layout, build and test commands for every part and the release procedure: [AGENTS.md](AGENTS.md) · [contribution guidance](CONTRIBUTING.md).

## Licenses

Project code: [MIT](LICENSE), Copyright (c) 2026 Svetomir. The LibreHardwareMonitor library and PawnIO installer retain their own redistribution terms: [THIRD-PARTY.txt](windows/resources-widget/installer/payload/THIRD-PARTY.txt). Project licensing does not replace dependency terms. No provider affiliation or endorsement is implied.
