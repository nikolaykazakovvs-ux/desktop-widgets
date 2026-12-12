# Contributing

This is an alpha project under the [MIT License](LICENSE). It ships cross-platform AI Limits packages for Windows and macOS (`xplat/`), classic Windows WPF editions and the Widgets Bridge. By submitting a contribution, you agree to license it under MIT. Repository layout and project rules are in [AGENTS.md](AGENTS.md).

## Useful bug reports

Include the operating system and architecture, the widget, edition and version affected (AI Limits `xplat` 0.5.0, classic WPF 1.1.0 or System Resources), a minimal reproduction, expected/actual behavior and the exact source revision or release tag. For providers, include the CLI version and a **redacted structure**, not the full authenticated response. Distinguish fresh, stale and missing data. Hardware reports should name the sensor source and whether optional monitoring software was installed. For an update problem, add the application version and the last lines of `updates/update.log` from the profile directory after redacting paths.

Never attach credentials, tokens, account files, `state.json`, raw logs, network journals or private executable paths without inspecting and redacting them first. Do not paste provider secrets into an issue. Report a suspected secret exposure privately to the repository owner through an available private channel.

## Local workflow

The build scripts do not stop or launch an installed widget. Keep development output separate from a running installation: use the `--config-dir` and `--telemetry-dir` options of `xplat`, or an output directory outside the sources, and never point tests at a real profile or at the canonical telemetry directory of a working installation. Do not change autostart, notification-area settings or credentials while testing without an explicit user action.

Keep provider calls opt-in. Prefer synthetic parser fixtures for automated work; never query live accounts or launch authenticated provider CLIs merely to verify a pull request. The existing `--fixtures` mechanism of the classic widget can fall back to live sources when a fixture is missing: it is **not an offline sandbox**. Pair any fixture work with an explicit provider allowlist and complete fixtures. In `xplat` the `--fixture-usage <file>` mode requires an explicit `--telemetry-dir`.

For a change, verify the smallest relevant behavior, compile the affected part, parse example JSON and document untested runtime or hardware behavior. Do not claim platform support from compilation alone. Statements about behavior in documents (command-line keys, paths, menu item names, defaults) must match the code of the branch. Do not put machine-specific details (user names, personal directories, drive letters) into documents; write example paths relative to `$PWD` or use standard environment variables.

## Build and test

Each command runs from the repository root. Output directories must be new or empty directories outside the source folders (`.work/` is ignored by Git).

### AI Limits, cross-platform edition (`xplat/`)

Requires the .NET SDK 10 and, for the checks below that use Python, Python 3.11 or newer.

```sh
dotnet build xplat/Limits.Xplat.sln -c Release
dotnet run --project xplat/Limits.Tests -c Release
```

The test project is an xUnit v3 executable. Part of the tests are platform-specific and are skipped explicitly on another system. The published quota snapshots from the tests can be validated against the contract (install `telemetry/tests/requirements.txt` first):

```sh
python -m pip install -r telemetry/tests/requirements.txt
python xplat/scripts/validate_contract.py <directory-with-quotas-snapshot.json>
```

Packages and their checks (the same steps run in the `Limits · Windows and macOS` workflow):

```powershell
.\xplat\scripts\package-windows.ps1 -Destination "$PWD\.work\Limits-win-x64.zip"
python xplat/tests/updater/cycle.py "$PWD/.work/update-cycle" "$PWD/.work/Limits-win-x64.zip" win-x64
python xplat/tests/updater/release_test.py "$PWD/.work/release-test" "$PWD/.work/Limits-win-x64.zip"
```

```sh
bash xplat/scripts/archive-macos.sh "$PWD/.work/Limits-osx-arm64.zip" osx-arm64   # or osx-x64, on a Mac
bash xplat/tests/updater/mac-helper-test.sh "$PWD/.work/mock-bundle"
```

`package-windows.ps1` and `archive-macos.sh` call `python` to build the file inventory, so Python must be on `PATH`. `xplat/scripts/package-macos.sh <bundle-path> [rid]` builds only the bundle. `cycle.py` installs an older package, applies a newer one with `--apply-update-zip`, and covers a failed probe and a rollback; it takes the archive and its RID. The workflow also starts the extracted GUI application with `--selftest <directory> --selftest-seconds 3 --fixture-usage xplat/fixtures/claude-get-usage.json --telemetry-dir <directory> --config-dir <directory>` and checks `report.json`, `card.png` and the published snapshot. Visual acceptance criteria are in [docs/limits-widget-parity.md](docs/limits-widget-parity.md).

### AI Limits, classic WPF edition (`windows/limits-widget`)

Requires Windows PowerShell and the .NET Framework 4.8 compiler; no separate .NET SDK.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\limits-widget\build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\limits-widget\tests\run.ps1 -OutDir "$PWD\.work\limits-tests"
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-limits-release.ps1 -OutputDirectory "$PWD\.work\limits-release"
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test-limits-release.ps1 -ArtifactsDirectory "$PWD\.work\limits-release" -ResultsDirectory "$PWD\.work\limits-test-results"
```

`tests\run.ps1` compiles the real sources with fake provider CLIs and uses neither accounts nor an installed copy. `windows-ci.yml` runs `tests\run.ps1` and the release build and validation without network access.

### System Resources (`windows/resources-widget`)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\resources-widget\build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\resources-widget\tests\run-tests.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\resources-widget\installer\build-setup.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\telemetry\publisher-tests\resources\run.ps1 -CompileOnly
```

Building the installer with its helper requires the pinned LibreHardwareMonitor dependencies and the official signed PawnIO installer; preserve their checksums and redistribution notices. The publisher test script restricts its `-WorkRoot` directory; see the check at the top of the script if it refuses the default.

### Telemetry and Widgets Bridge (`telemetry/`)

```powershell
python -m pip install -r telemetry/tests/requirements.txt
python -m unittest discover -s telemetry/tests -v
powershell -NoProfile -ExecutionPolicy Bypass -File .\telemetry\publisher-tests\quotas\run.ps1 -OutDir "$PWD\.work\quotas-harness"
```

The Bridge itself needs Node.js 20 or newer: `npm ci` and `npm test` in `telemetry/bridge`. Installation, client registration and verification are described in [docs/ai-telemetry-installation.md](docs/ai-telemetry-installation.md); contract changes follow [docs/ai-telemetry-contract.md](docs/ai-telemetry-contract.md).

## Release of `xplat` by tag

Only AI Limits `xplat` is published this way; the classic widget and System Resources are not updated by this mechanism. The version is kept in one place, `xplat/Directory.Build.props`; the macOS `Info.plist` and the package inventory take it from there.

Every `v*` tag starts this workflow, so tag releases of the other products in this repository with their own prefix (for example `classic-vX.Y.Z` or `resources-vX.Y.Z`). A `v*` tag that does not match the `xplat` version publishes nothing, but it runs the whole matrix and leaves a failed run.

1. Raise `<Version>` in `xplat/Directory.Build.props` to a stable `X.Y.Z` (no pre-release suffix) and merge it into `main` through the usual review. The `Limits · Windows and macOS` workflow must pass on that commit.
2. Create the tag `vX.Y.Z` on that commit (the tag must equal `v` plus the version exactly) and push it. Without the tag nothing is published.
3. CI builds `Limits-win-x64.zip`, `Limits-osx-arm64.zip` and `Limits-osx-x64.zip`, runs the tests and the GUI checks on all three platforms, then `xplat/scripts/release.py` verifies the tag against the version, the archive inventories and hashes, and writes `SHA256SUMS.txt` and `release-manifest.json`. A tag that differs from the version fails the job without publishing.
4. The release job publishes the three archives, `SHA256SUMS.txt` and `release-manifest.json` immediately (not as a draft) under the title `Лимиты нейросетей vX.Y.Z — Windows и macOS`.
5. Check that the workflow started for the tag, that the release has these five files and that the application finds it: **Updates → Check for updates** (menu «Обновления» → «Проверить обновления») in a build with a lower version. Integrity is checked only by SHA-256 (manifest, `SHA256SUMS.txt` and the inventory inside the archive); there is no code-signing key beyond that.

### Staged release

A release can start with some platforms and get the others later under the same tag, for example macOS first and Windows after acceptance on Windows. Clients of a platform that is not in the manifest yet keep their version and are not offered the release.

1. Before pushing the tag, set the repository variable `LIMITS_RELEASE_PLATFORMS` to the first platforms, for example `osx-arm64,osx-x64`. Without the variable a tag publishes all three. The title of a new release names only the published systems.
2. To add a platform, start the `Limits · Windows and macOS` workflow manually from `main` with `release_tag` set to the existing tag and `platforms` listing every platform the release must contain afterwards:

   ```powershell
   gh workflow run limits-cross-platform.yml --ref main -f release_tag=vX.Y.Z -f platforms=win-x64,osx-arm64,osx-x64
   ```

   The run must start from `main`. It resolves the tag to one commit, builds and tests that commit on all three platforms, and before publishing checks that the tag still points at it. The release itself is the reference for what is published: the job downloads the archives listed in its `release-manifest.json` (or in `SHA256SUMS.txt` if an interrupted run left no manifest), checks their hashes and reuses them byte for byte. It uploads only the new archives, then `SHA256SUMS.txt` and, last, `release-manifest.json`. An archive that the release holds but its manifest does not list is a leftover of an interrupted run: no updater uses it, and the run replaces it with its own build if that platform is requested, or stops otherwise. A run that would drop a published platform fails, a draft release stops the run (an interrupted run may leave a draft without some of its archives: delete it and start the run again), and a run with nothing new publishes nothing. Release jobs for one tag never overlap; GitHub cancels an older run still waiting for its turn, and such a run published nothing and only needs to be started again. Afterwards remove the variable and update the release title and notes by hand.

   Tags before v0.5.0 carry a `release.py` without `--rids`, so for them the job can only publish all three platforms at once.
3. Without CI the same result comes from `python xplat/scripts/release.py release <directory> vX.Y.Z` over the published archives plus the new one: published archives keep their hashes, so only the new archive, `SHA256SUMS.txt` and `release-manifest.json` are uploaded, in that order (`gh release upload … --clobber` for the last two).

Not covered by CI and checked manually before announcing a release: elevation prompt when installing into a protected folder, first launch on a clean Mac under Gatekeeper, and an update from a really published release.

## Documentation

`README.md`, `README.ru.md` and `xplat/README.md` describe the same release and must agree with each other and with the code: archive names, versions, paths and menu names. When the version changes, update the three together. Links inside the repository are checked with a script before a pull request is submitted. The `docs/index.html` site is standalone HTML/CSS with no dependencies. Check narrow and wide layouts, keyboard focus, link targets and readable contrast after editing. Use actual application exports. Label controlled sample data as demo data and distinguish it from real sensor readings. Ensure the site works under the GitHub Pages project subpath. Validate release asset names and image targets; publication must be verified separately from local checks. Do not claim a clean-machine installation was tested when only extraction or a dry run was performed.

## Dependencies, sensors and installer

Sensor dependencies retain their upstream licences. Preserve the installer payload notices, verify official checksums and signatures, and keep startup and elevation opt-in.

## Local CPU sensor helper

Preserve the [local sensor security contract](docs/sensor-security.md): direct CPU-only library reads, no server/listener, protected per-user Program Files installation, SYSTEM/administrator write access, target-user read access, and NETWORK denied. The elevated task must use a fixed protected executable and working directory, without consuming user-controlled commands or configuration. Validate the user, schema, timestamp and temperature before displaying helper data; readings older than five seconds or from the future are unavailable.

Test lifecycle boundaries independently: install with ordinary UAC approval, record actual task/ACL ownership and listeners, verify fresh readings and stale-data rejection, then remove only the helper's own task and allowlisted files. Preserve the shared PawnIO driver and any existing external LibreHardwareMonitor installation. Document actual acceptance separately from compilation, extraction, mocked checks or a dry run. Do not disable working external integrations or the network journal as a substitute for fixing helper isolation.
