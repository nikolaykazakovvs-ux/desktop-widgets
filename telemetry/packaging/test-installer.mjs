// node --test telemetry/packaging/test-installer.mjs — cross-platform unit & integration tests for installer.mjs.
// All temporary files are isolated under <repo>/.work/installer-tests; real client configs and
// %LOCALAPPDATA%\DesktopWidgets are never written.
import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import {
  mkdirSync, mkdtempSync, writeFileSync, readFileSync, rmSync, existsSync,
  readdirSync, symlinkSync, statSync, lstatSync, chmodSync, renameSync
} from 'node:fs';
import { join, resolve, dirname, basename } from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFileSync, spawn } from 'node:child_process';
import fs from 'node:fs';
import { syncBuiltinESMExports } from 'node:module';
import { querySddlSync, closeSddlHelper } from '../bridge/sddl-helper.mjs';
import { getCurrentUserSid } from '../bridge/reader.mjs';
import {
  wordSort, defaultInstallRoot, defaultTelemetryDir, assertSafeInstallRoot, testVersionId,
  getSha256, getSha256Bytes, getManifestFiles, newManifestObject, computeVersionIdFromFiles,
  computeSourceVersionPlan, testManifest, testPrivateDirectory, assertPrivateInstallRoot,
  resolveWriteTargetPath, writeAtomicBytes, buildPosixLauncher, writeLaunchers,
  getBridgeContract, getBridgeCapabilities, writeDiscovery, readCurrent,
  decodeTomlString, editJsonMcpServers, editTomlMcpServer, newConfigBackup, getClientAdapters,
  invokeClientAdapter, detectRunningClientProcesses, getRunningNodeCommandLines,
  registerClients, installBridge, uninstallBridge, testBridgeHealth, parseCliArgs
} from './installer.mjs';

const here = fileURLToPath(new URL('.', import.meta.url));
const repo = resolve(here, '..', '..');
const workRoot = join(repo, '.work', 'installer-tests');
rmSync(workRoot, { recursive: true, force: true });
mkdirSync(workRoot, { recursive: true });
after(() => {
  closeSddlHelper();
  try { rmSync(workRoot, { recursive: true, force: true }); } catch {}
});
const tempDir = prefix => mkdtempSync(join(workRoot, prefix));
const B = s => Buffer.from(s, 'utf8');
const S = b => Buffer.from(b).toString('utf8');

test('defaultInstallRoot and defaultTelemetryDir across win32, darwin, linux', () => {
  assert.equal(
    defaultInstallRoot({ LOCALAPPDATA: 'C:\\Users\\alice\\AppData\\Local' }, 'win32'),
    'C:\\Users\\alice\\AppData\\Local\\DesktopWidgets\\bridge'
  );
  assert.equal(
    defaultTelemetryDir({ LOCALAPPDATA: 'C:\\Users\\alice\\AppData\\Local' }, 'win32'),
    'C:\\Users\\alice\\AppData\\Local\\DesktopWidgets\\telemetry'
  );
  assert.equal(
    defaultInstallRoot({ HOME: '/Users/alice' }, 'darwin'),
    '/Users/alice/Library/Application Support/DesktopWidgets/bridge'
  );
  assert.equal(
    defaultTelemetryDir({ HOME: '/Users/alice' }, 'darwin'),
    '/Users/alice/Library/Application Support/DesktopWidgets/telemetry'
  );
  assert.equal(
    defaultInstallRoot({ HOME: '/home/alice' }, 'linux'),
    '/home/alice/.local/state/DesktopWidgets/bridge'
  );
  assert.equal(
    defaultInstallRoot({ HOME: '/home/alice', XDG_STATE_HOME: '/var/state' }, 'linux'),
    '/var/state/DesktopWidgets/bridge'
  );
  assert.equal(
    defaultInstallRoot({ HOME: '/home/alice', XDG_STATE_HOME: '//srv/state' }, 'linux'),
    '/srv/state/DesktopWidgets/bridge'
  );
  assert.equal(
    defaultTelemetryDir({ HOME: '/home/alice', XDG_STATE_HOME: '//srv/state' }, 'linux'),
    '/srv/state/DesktopWidgets/telemetry'
  );
  assert.equal(
    defaultInstallRoot({ HOME: '/home/alice', XDG_STATE_HOME: 'relative/state' }, 'linux'),
    '/home/alice/.local/state/DesktopWidgets/bridge'
  );
});

test('assertSafeInstallRoot: rejects relative, root, non-canonical POSIX paths and symlinks/reparse points', () => {
  assert.throws(() => assertSafeInstallRoot('relative\\bridge', 'win32'), /InstallRoot must be absolute/);
  assert.throws(() => assertSafeInstallRoot('C:\\', 'win32'), /InstallRoot must not be a drive root/);
  assert.throws(() => assertSafeInstallRoot('relative/bridge', 'darwin'), /InstallRoot must be absolute/);
  assert.throws(() => assertSafeInstallRoot('/', 'darwin'), /InstallRoot must not be a drive root/);
  assert.throws(() => assertSafeInstallRoot('//server/bridge', 'darwin'), /InstallRoot must be absolute/);
  assert.throws(() => assertSafeInstallRoot('/Users//alice/bridge', 'darwin'), /InstallRoot must be canonical/);
  assert.throws(() => assertSafeInstallRoot('/Users/alice/../bob/bridge', 'darwin'), /InstallRoot must be canonical/);

  const base = tempDir('reparse-');
  const target = join(base, 'target');
  const link = join(base, 'link');
  mkdirSync(target, { recursive: true });
  symlinkSync(target, link, 'junction');
  try {
    assert.throws(() => assertSafeInstallRoot(link, process.platform), /reparse point/);
    const parentWithChildLink = join(base, 'root-with-child');
    mkdirSync(parentWithChildLink, { recursive: true });
    symlinkSync(target, join(parentWithChildLink, 'nested-link'), 'junction');
    assert.throws(() => assertSafeInstallRoot(parentWithChildLink, process.platform), /reparse point/);
  } finally {
    rmSync(base, { recursive: true, force: true });
  }
});

test('POSIX launchers: chmod 0755, pinned process.execPath + fallbacks, space-safe quoting, exec without hanging sh, cli.mjs vs server.mjs', () => {
  const ver = '1.0.0-abcdef012345';
  const pinnedWithSpaceAndQuote = "/Applications/Node's Dir/bin/node";
  const cliScript = buildPosixLauncher(ver, 'cli.mjs', pinnedWithSpaceAndQuote);
  const srvScript = buildPosixLauncher(ver, 'server.mjs', pinnedWithSpaceAndQuote);

  assert.ok(cliScript.startsWith('#!/bin/sh\n'), 'POSIX shebang with LF');
  assert.ok(!cliScript.includes('\r\n'), 'LF line endings only');
  assert.ok(cliScript.includes("PINNED_NODE='/Applications/Node'\\''s Dir/bin/node'"), 'single-quote shell escaping');
  assert.ok(cliScript.includes('for candidate in "$PINNED_NODE" "/opt/homebrew/bin/node" "/usr/local/bin/node"; do'), 'fallback paths in order');
  assert.ok(cliScript.includes('command -v node'), 'command -v node fallback');
  assert.ok(cliScript.includes(`exec "$NODE_BIN" "$SCRIPT_DIR/versions/${ver}/bridge/cli.mjs" "$@"`), 'cli launcher execs cli.mjs');
  assert.ok(srvScript.includes(`exec "$NODE_BIN" "$SCRIPT_DIR/versions/${ver}/bridge/server.mjs" "$@"`), 'server launcher execs server.mjs');

  // Write launchers and discovery in a macOS-shaped path containing spaces ("Application Support")
  const macHome = tempDir('mac-home-');
  const macRoot = join(macHome, 'Library', 'Application Support', 'DesktopWidgets', 'bridge');
  const vdir = join(macRoot, 'versions', ver);
  mkdirSync(join(vdir, 'bridge'), { recursive: true });
  mkdirSync(join(vdir, 'schema'), { recursive: true });
  writeFileSync(join(vdir, 'manifest.json'), JSON.stringify({ id: ver, version: '1.0.0', files: [] }));
  writeFileSync(join(macRoot, 'current.json'), JSON.stringify({ current: ver, previous: null, installed_at: '2026-01-01T00:00:00Z' }));
  writeFileSync(join(vdir, 'schema', 'bridge-output.schema.json'), readFileSync(join(repo, 'telemetry', 'schema', 'bridge-output.schema.json')));
  writeFileSync(join(vdir, 'schema', 'read-diagnostics.schema.json'), readFileSync(join(repo, 'telemetry', 'schema', 'read-diagnostics.schema.json')));
  writeFileSync(join(vdir, 'bridge', 'core.mjs'), "const e = { schema_extension: 'api-limits/1.1.0' };\n");
  writeFileSync(join(vdir, 'bridge', 'reader.mjs'), "export const FILES = { hardware: 'hardware-snapshot.json', quotas: 'quotas-snapshot.json', api: 'api-balances-snapshot.json' };\n");
  writeFileSync(join(vdir, 'bridge', 'options.mjs'), "if (cli && i === 0 && flag === 'facts') continue;\nif (cli && i === 0 && flag === 'diagnose') { options.command = 'diagnose'; continue; }\n");
  writeFileSync(join(vdir, 'bridge', 'diagnostics.mjs'), "export const x = 1;\n");

  writeLaunchers(macRoot, ver, { platform: 'darwin', execPath: '/opt/homebrew/bin/node' });
  assert.equal(existsSync(join(macRoot, 'widgets-bridge')), true);
  assert.equal(existsSync(join(macRoot, 'widgets-bridge-server')), true);
  assert.equal(existsSync(join(macRoot, 'widgets-bridge.cmd')), false, 'no .cmd launchers on macOS');
  assert.equal(existsSync(join(macRoot, 'bridge-cli.cmd')), false);

  const posixHome = '/Users/alice';
  writeDiscovery(macRoot, ver, { platform: 'darwin', env: { HOME: posixHome } });
  const disc = JSON.parse(readFileSync(join(macRoot, 'discovery.json'), 'utf8'));
  assert.equal(disc.kind, 'widgets-bridge-discovery');
  assert.equal(disc.bridge.version_id, ver);
  assert.equal(disc.telemetry_dir, '/Users/alice/Library/Application Support/DesktopWidgets/telemetry');
  assert.ok(disc.launchers.cli.endsWith('/widgets-bridge'));
  assert.ok(disc.launchers.mcp_server.endsWith('/widgets-bridge-server'));
  assert.equal(disc.commands.facts, `"${disc.launchers.cli}" facts --json`);
  assert.equal(disc.commands.diagnose, `"${disc.launchers.cli}" diagnose --json`);
  assert.deepEqual(disc.commands.mcp.tools, ['get_telemetry_and_quotas', 'get_read_diagnostics']);
});

test('JSON and TOML registration engines: byte preservation, macOS paths with spaces, case sensitivity by OS, ambiguity rejection', () => {
  const macLauncher = '/Users/alice/Library/Application Support/DesktopWidgets/bridge/widgets-bridge-server';
  const macLauncher2 = '/Users/alice/Other Bridge/widgets-bridge-server';
  const name = 'widgets-bridge';
  const jDesired = (cmd = macLauncher) => ({ type: 'stdio', command: cmd, args: [] });
  const tDesired = (cmd = macLauncher) => ({ command: cmd, args: [], startup_timeout_sec: 20, tool_timeout_sec: 30 });

  // JSON: insert, idempotence, byte-identical removal, BOM/CRLF preservation
  const jOrig = '{\n  "numStartups": 3,\n  "mcpServers": {\n    "keep": {\n      "command": "x",\n      "args": ["--flag"]\n    }\n  },\n  "tail": [1, 2.50, true, null]\n}\n';
  const jAdd = editJsonMcpServers({ bytes: B(jOrig), name, desired: jDesired(), launcher: macLauncher, platform: 'darwin' });
  assert.equal(jAdd.status, 'registered');
  assert.equal(jAdd.changed, true);
  const parsedJ = JSON.parse(S(jAdd.bytes));
  assert.equal(parsedJ.mcpServers['widgets-bridge'].command, macLauncher);
  assert.ok(S(jAdd.bytes).includes('"tail": [1, 2.50, true, null]'), 'number literal 2.50 preserved');

  const jAgain = editJsonMcpServers({ bytes: jAdd.bytes, name, desired: jDesired(), launcher: macLauncher, platform: 'darwin' });
  assert.equal(jAgain.status, 'already');
  assert.equal(jAgain.changed, false);

  // Case difference in command: already on darwin/win32, updated on linux
  const upperLauncher = macLauncher.toUpperCase();
  assert.equal(
    editJsonMcpServers({ bytes: jAdd.bytes, name, desired: jDesired(upperLauncher), launcher: upperLauncher, platform: 'darwin' }).status,
    'already'
  );
  assert.equal(
    editJsonMcpServers({ bytes: jAdd.bytes, name, desired: jDesired(upperLauncher), launcher: upperLauncher, platform: 'linux' }).status,
    'updated'
  );

  const jRem = editJsonMcpServers({ bytes: jAdd.bytes, name, desired: jDesired(), launcher: macLauncher, remove: true, platform: 'darwin' });
  assert.equal(jRem.status, 'removed');
  assert.equal(Buffer.compare(jRem.bytes, B(jOrig)), 0, 'JSON round-trip restores exact bytes');

  // TOML: path with spaces ("Application Support") and path with apostrophe
  const tOrig = 'model = "o3"\n\n[mcp_servers.keep]\ncommand = \'k\'\nargs = []\n\n# User comment above next section\n[other]\nx = 1\n';
  const tAdd = editTomlMcpServer({ bytes: B(tOrig), name, desired: tDesired(), launcher: macLauncher, platform: 'darwin' });
  assert.equal(tAdd.status, 'registered');
  assert.ok(S(tAdd.bytes).includes(`command = '${macLauncher}'`), 'path with spaces in literal TOML string');
  assert.equal(
    editTomlMcpServer({ bytes: tAdd.bytes, name, desired: tDesired(), launcher: macLauncher, platform: 'darwin' }).status,
    'already'
  );
  assert.equal(
    editTomlMcpServer({ bytes: tAdd.bytes, name, desired: tDesired(upperLauncher), launcher: upperLauncher, platform: 'darwin' }).status,
    'already'
  );
  assert.equal(
    editTomlMcpServer({ bytes: tAdd.bytes, name, desired: tDesired(upperLauncher), launcher: upperLauncher, platform: 'linux' }).status,
    'updated'
  );
  const tRem = editTomlMcpServer({ bytes: tAdd.bytes, name, desired: tDesired(), launcher: macLauncher, remove: true, platform: 'darwin' });
  assert.equal(tRem.status, 'removed');
  assert.equal(Buffer.compare(tRem.bytes, B(tOrig)), 0, 'TOML round-trip restores exact bytes');

  // Path with both space and apostrophe uses escaped basic string in TOML
  const aposLauncher = "/Users/o'connor/Library/Application Support/DesktopWidgets/bridge/widgets-bridge-server";
  const tApos = editTomlMcpServer({ bytes: B(''), name, desired: tDesired(aposLauncher), launcher: aposLauncher, platform: 'darwin' });
  assert.equal(tApos.status, 'registered');
  assert.ok(S(tApos.bytes).includes(`command = "${aposLauncher}"`));
  assert.equal(
    editTomlMcpServer({ bytes: tApos.bytes, name, desired: tDesired(aposLauncher), launcher: aposLauncher, platform: 'darwin' }).status,
    'already'
  );

  // Kept other install unless anyInstall is true
  assert.equal(
    editTomlMcpServer({ bytes: tAdd.bytes, name, desired: tDesired(macLauncher2), launcher: macLauncher2, remove: true, platform: 'darwin' }).status,
    'kept_other_install'
  );
  assert.equal(
    editTomlMcpServer({ bytes: tAdd.bytes, name, desired: tDesired(macLauncher2), launcher: macLauncher2, remove: true, anyInstall: true, platform: 'darwin' }).status,
    'removed'
  );
});

test('POSIX InstallRoot privacy checks: 0700 accepted, foreign uid and 0755 mode refused', () => {
  const dir = tempDir('posix-priv-');
  const origLstat = fs.lstatSync;
  let fakeUid = 501;
  let fakeMode = 0o40700;
  fs.lstatSync = function (p, opts) {
    const st = origLstat.call(this, p, opts);
    if (resolve(String(p)) === resolve(dir)) {
      st.uid = fakeUid;
      st.mode = fakeMode;
    }
    return st;
  };
  syncBuiltinESMExports();
  try {
    assert.deepEqual(testPrivateDirectory(dir, { platform: 'darwin', getuid: () => 501 }), { ok: true, problems: [] });
    assert.doesNotThrow(() => assertPrivateInstallRoot(dir, { platform: 'darwin', getuid: () => 501 }));

    fakeMode = 0o40755;
    const modeCheck = testPrivateDirectory(dir, { platform: 'darwin', getuid: () => 501 });
    assert.equal(modeCheck.ok, false);
    assert.ok(modeCheck.problems.includes('mode 0755'));
    assert.throws(() => assertPrivateInstallRoot(dir, { platform: 'darwin', getuid: () => 501 }), /accessible to other principals.*mode 0755/);

    fakeMode = 0o40700;
    fakeUid = 0;
    const ownerCheck = testPrivateDirectory(dir, { platform: 'darwin', getuid: () => 501 });
    assert.equal(ownerCheck.ok, false);
    assert.ok(ownerCheck.problems.includes('owner 0'));
    assert.throws(() => assertPrivateInstallRoot(dir, { platform: 'darwin', getuid: () => 501 }), /accessible to other principals.*owner 0/);
  } finally {
    fs.lstatSync = origLstat;
    syncBuiltinESMExports();
  }
});

test('end-to-end macOS (simulated darwin) lifecycle in temporary home: --dry-run, install, idempotency, update, rollback, uninstall', () => {
  const toPosix = p => (process.platform === 'win32' && /^[A-Za-z]:\\/.test(p) ? p.slice(2).replaceAll('\\', '/') : p);
  const simBase = tempDir('mac-e2e-');
  const simHomeWin = join(simBase, 'Users', 'alice');
  const simRootWin = join(simHomeWin, 'Library', 'Application Support', 'DesktopWidgets', 'bridge');
  const simHome = toPosix(simHomeWin);
  const simRoot = toPosix(simRootWin);

  // Create fake client configurations for the 4 supported clients
  mkdirSync(join(simHomeWin, '.codex'), { recursive: true });
  mkdirSync(join(simHomeWin, '.kimi-code'), { recursive: true });
  mkdirSync(join(simHomeWin, '.gemini', 'config'), { recursive: true });
  const claudePath = join(simHomeWin, '.claude.json');
  const codexPath = join(simHomeWin, '.codex', 'config.toml');
  const kimiPath = join(simHomeWin, '.kimi-code', 'mcp.json');
  const agyPath = join(simHomeWin, '.gemini', 'config', 'mcp_config.json');

  writeFileSync(claudePath, '{\n  "numStartups": 5,\n  "mcpServers": {\n    "keep": { "type": "stdio", "command": "k", "args": [] }\n  }\n}\n');
  writeFileSync(codexPath, 'model = "o3"\n\n[mcp_servers.keep]\ncommand = \'k\'\nargs = []\n');
  writeFileSync(kimiPath, '{\n  "mcpServers": {\n    "keep": { "command": "k", "args": [] }\n  }\n}\n');
  writeFileSync(agyPath, '{\n  "mcpServers": {\n    "keep": { "command": "k", "args": [] }\n  }\n}\n');
  const origHashes = [claudePath, codexPath, kimiPath, agyPath].map(getSha256);

  // Mock lstatSync on Windows so simulated darwin sees uid=501 and mode=0700 on simRoot
  const origLstat = fs.lstatSync;
  fs.lstatSync = function (p, opts) {
    const st = origLstat.call(this, p, opts);
    if (!st) return st;
    st.uid = 501;
    if (st.isDirectory()) st.mode = 0o40700;
    return st;
  };
  syncBuiltinESMExports();
  try {
    // 1. --dry-run changes nothing on disk (no installRoot created, no client configs edited, no backups)
    const dry = installBridge({
      sourceRoot: repo,
      installRoot: simRoot,
      registerClients: true,
      clientsHomeDir: simHome,
      dryRun: true,
      platform: 'darwin',
      env: { HOME: simHome },
      getuid: () => 501,
    });
    assert.equal(dry.exitCode, 0);
    assert.equal(dry.report.dryRun, true);
    assert.equal(dry.report.action, 'installed');
    assert.equal(testVersionId(dry.report.current), true);
    assert.equal(existsSync(simRootWin), false, '--dry-run must not create InstallRoot');
    assert.deepEqual([claudePath, codexPath, kimiPath, agyPath].map(getSha256), origHashes, '--dry-run must not touch client configs');
    assert.equal(dry.report.registration.filter(c => c.status === 'registered' && c.applied === false).length, 4);

    // 2. Real install + client registration on simulated macOS
    const inst1 = installBridge({
      sourceRoot: repo,
      installRoot: simRoot,
      registerClients: true,
      clientsHomeDir: simHome,
      platform: 'darwin',
      env: { HOME: simHome },
      getuid: () => 501,
    });
    assert.equal(inst1.exitCode, 0);
    assert.equal(inst1.report.action, 'installed');
    const v1 = inst1.report.current;
    assert.equal(v1, dry.report.current, 'dry-run and real install compute identical version ID');
    assert.equal(existsSync(join(simRootWin, 'widgets-bridge')), true);
    assert.equal(existsSync(join(simRootWin, 'widgets-bridge-server')), true);
    assert.equal(existsSync(join(simRootWin, 'discovery.json')), true);

    const expectedLauncher = `${simRoot}/widgets-bridge-server`;
    assert.equal(JSON.parse(readFileSync(claudePath, 'utf8')).mcpServers['widgets-bridge'].command, expectedLauncher);
    assert.ok(readFileSync(codexPath, 'utf8').includes(`command = '${expectedLauncher}'`), 'space in Application Support quoted in config.toml');
    assert.equal(JSON.parse(readFileSync(kimiPath, 'utf8')).mcpServers['widgets-bridge'].command, expectedLauncher);
    assert.equal(JSON.parse(readFileSync(agyPath, 'utf8')).mcpServers['widgets-bridge'].command, expectedLauncher);

    const postRegHashes = [claudePath, codexPath, kimiPath, agyPath].map(getSha256);

    // 3. Idempotency: second install + registration produces already-present / already and zero file changes
    const inst2 = installBridge({
      sourceRoot: repo,
      installRoot: simRoot,
      registerClients: true,
      clientsHomeDir: simHome,
      platform: 'darwin',
      env: { HOME: simHome },
      getuid: () => 501,
    });
    assert.equal(inst2.exitCode, 0);
    assert.equal(inst2.report.action, 'already-present');
    assert.equal(inst2.report.registration.filter(c => c.status === 'already' && c.applied === false).length, 4);
    assert.deepEqual([claudePath, codexPath, kimiPath, agyPath].map(getSha256), postRegHashes);

    // 4. Health check passes on the macOS installation
    const health1 = testBridgeHealth({
      installRoot: simRoot,
      platform: 'darwin',
      env: { HOME: simHome },
      getuid: () => 501,
    });
    assert.equal(health1.exitCode, 0, JSON.stringify(health1.report));
    assert.equal(health1.report.ok, true);

    // 5. Update to a second version + Rollback restores v1
    const src2 = join(simBase, 'src2');
    mkdirSync(join(src2, 'telemetry'), { recursive: true });
    for (const d of ['bridge', 'schema', 'fixtures']) {
      fs.cpSync(join(repo, 'telemetry', d), join(src2, 'telemetry', d), { recursive: true });
    }
    writeFileSync(join(src2, 'telemetry', 'bridge', 'cli.mjs'), readFileSync(join(repo, 'telemetry', 'bridge', 'cli.mjs'), 'utf8') + '\n// v2\n');

    const upd = installBridge({
      sourceRoot: src2,
      installRoot: simRoot,
      platform: 'darwin',
      env: { HOME: simHome },
      getuid: () => 501,
    });
    assert.equal(upd.exitCode, 0);
    const v2 = upd.report.current;
    assert.notEqual(v2, v1);
    assert.equal(upd.report.previous, v1);

    // Rollback --dry-run does not switch version
    const rbDry = installBridge({
      installRoot: simRoot,
      rollback: true,
      dryRun: true,
      platform: 'darwin',
      env: { HOME: simHome },
      getuid: () => 501,
    });
    assert.equal(rbDry.exitCode, 0);
    assert.equal(rbDry.report.dryRun, true);
    assert.equal(readCurrent(simRootWin).current, v2, 'rollback dry-run kept v2 active');

    // Real rollback restores v1
    const rb = installBridge({
      installRoot: simRoot,
      rollback: true,
      platform: 'darwin',
      env: { HOME: simHome },
      getuid: () => 501,
    });
    assert.equal(rb.exitCode, 0);
    assert.equal(rb.report.current, v1);
    assert.equal(readCurrent(simRootWin).current, v1);
    assert.equal(JSON.parse(readFileSync(join(simRootWin, 'discovery.json'), 'utf8')).bridge.version_id, v1);
    assert.ok(readFileSync(join(simRootWin, 'widgets-bridge'), 'utf8').includes(`versions/${v1}/bridge/cli.mjs`));

    // 6. Uninstall --dry-run changes nothing, then real uninstall removes installRoot and restores original client configs
    const unDry = uninstallBridge({
      installRoot: simRoot,
      clientsHomeDir: simHome,
      dryRun: true,
      platform: 'darwin',
      env: { HOME: simHome },
    });
    assert.equal(unDry.exitCode, 0);
    assert.equal(existsSync(join(simRootWin, 'current.json')), true, 'uninstall dry-run kept files');

    const un = uninstallBridge({
      installRoot: simRoot,
      clientsHomeDir: simHome,
      platform: 'darwin',
      env: { HOME: simHome },
    });
    assert.equal(un.exitCode, 0);
    assert.equal(existsSync(simRootWin), false, 'empty InstallRoot removed after uninstall');
    assert.deepEqual([claudePath, codexPath, kimiPath, agyPath].map(getSha256), origHashes, 'all 4 client configs restored byte-for-byte');
  } finally {
    fs.lstatSync = origLstat;
    syncBuiltinESMExports();
  }
});

test('CLI installer.mjs and PowerShell wrappers support -DryRun / --dry-run without disk changes', () => {
  const base = tempDir('cli-dry-');
  const root = join(base, 'bridge');
  const home = join(base, 'home');
  mkdirSync(join(home, '.codex'), { recursive: true });
  writeFileSync(join(home, '.claude.json'), '{\n  "mcpServers": {}\n}\n');
  const claudeHash = getSha256(join(home, '.claude.json'));

  const out = execFileSync(process.execPath, [
    join(here, 'installer.mjs'), 'install',
    '--source-root', repo,
    '--install-root', root,
    '--register-clients',
    '--clients-home-dir', home,
    '--dry-run',
  ], { encoding: 'utf8' });
  const parsed = JSON.parse(out);
  assert.equal(parsed.dryRun, true);
  assert.equal(parsed.action, 'installed');
  assert.equal(existsSync(root), false);
  assert.equal(existsSync(join(home, '.codex', 'config.toml')), false);
  assert.equal(getSha256(join(home, '.claude.json')), claudeHash);

  if (process.platform === 'win32') {
    const psOut = execFileSync('pwsh', [
      '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', join(here, 'Install-Bridge.ps1'),
      '-SourceRoot', repo, '-InstallRoot', root, '-RegisterClients', '-ClientsHomeDir', home, '-DryRun'
    ], { encoding: 'utf8' });
    const psParsed = JSON.parse(psOut.slice(psOut.indexOf('{')));
    assert.equal(psParsed.dryRun, true);
    assert.equal(psParsed.current, parsed.current);
    assert.equal(existsSync(root), false);
    assert.equal(getSha256(join(home, '.claude.json')), claudeHash);
  }
});

// ---------- Review finding 1 (MAJOR-1): Version ID <version>-<hex12> parity with PowerShell Common.ps1 ----------
test('version ID <version>-<hex12> parity with PowerShell Common.ps1 on installed versions, current tree and filename sets, and no duplicate version on identical update', () => {
  // 1. Word sort keeps hyphen order matching PowerShell 7 ICU Sort-Object -CaseSensitive:
  //    bridge/package-lock.json must sort before bridge/package.json.
  assert.ok(wordSort('bridge/package-lock.json', 'bridge/package.json') < 0, 'package-lock.json sorts before package.json');

  // 2. Regression fixtures of real installed versions 1.0.0-b60fd5eb5264 and 1.0.0-c5d62c0a7b44
  //    (when scrambled, sorting with wordSort + computeVersionIdFromFiles must reproduce the exact IDs,
  //     NOT 1.0.0-c582558c132d or 1.0.0-1760e3457712).
  const filesB60f = [
    { path: 'bridge/package.json', sha256: '45837ebdf8c94b47a60ef490a33b98145e7f689e4ac3724d88b6609e56a5ccd9' },
    { path: 'bridge/package-lock.json', sha256: 'a65034213dbc7e0125de1a7f8a43bef4e23d581ad37d574e0361d44a72436926' },
    { path: 'bridge/bridge-cli.cmd', sha256: '241882639d01bc1fb94d56e8e000f61b0ae0ce1bb6812edb3ce627b370bc302e' },
    { path: 'bridge/bridge-server.cmd', sha256: 'fbb323ae850670a2f71ca85d8a46497b0e4128ae45552b60fa1b2d1a85f24359' },
    { path: 'bridge/cli.mjs', sha256: 'a3a594c11141e8c8801cd8ecb0ea6bd365b784b73590ef113ab6c03ad80ce005' },
    { path: 'bridge/core.mjs', sha256: '88854733efcd7c933f574523d581eeb16cdbe15f35083f4a3eee569687350df1' },
    { path: 'bridge/diagnostics.mjs', sha256: 'fe23cad350ec666fa7b80fd62169ca29484bc626645e107384eef840c37e404d' },
    { path: 'bridge/options.mjs', sha256: '16e90c88bcc39fc8c000fddfd3b513f496a90af695d7ef50e49089025910d338' },
    { path: 'bridge/reader.mjs', sha256: '9ee1ea09eab7a848e001dd3ef569cbb25b78b9e7dea48e550e709ec3d17dd6d2' },
    { path: 'bridge/sddl-helper.mjs', sha256: '732d0e6c2bdf6033a4887ed39cef723f42503b1bf00bfa2721155ab9a5c8343f' },
    { path: 'bridge/sddl-worker.mjs', sha256: 'b807a7716727c779dbba05e2d2c77517f29db2a046de6e172fce879f9774f474' },
    { path: 'bridge/server.mjs', sha256: '5d70768836b45a6e5c4538a6557fbfbbfa853cc2964cb96660b1be42773552b2' },
    { path: 'bridge/test.mjs', sha256: 'ab81cf3cf9a43ff0d213d7663def91d25a4df15619ad85303b60c6e2725014cd' },
    { path: 'schema/bridge-output.schema.json', sha256: '1e996fd0b61651a98cfef6bb56d19a0eda53a93f1c6e0d354a35a51592f6176f' },
    { path: 'schema/common.schema.json', sha256: '957d2cf08c3ac3262b1eb80041515dc554ba321327adec23a3c704c33da44a30' },
    { path: 'schema/extensions/api-limits-v1.1.schema.json', sha256: '50005228c1fbe46720561ad5320d30b7f3db463b093f333941d2373351c47889' },
    { path: 'schema/hardware-snapshot.schema.json', sha256: '3dff0c1e6cb622f6b76ae667e4c9e82406f8061dce2ceeeffadf0d94775ebe87' },
    { path: 'schema/quotas-snapshot.schema.json', sha256: '7534e85baa4648ca1705d3f00ae269f7053665c338b46df7d66933f219c94f2c' },
    { path: 'schema/read-diagnostics.schema.json', sha256: 'caf824850679b50024911123b0887ca9baf652525247ca7d665df7f25e29656f' },
  ];
  const sortedB60f = [...filesB60f].sort((a, b) => wordSort(a.path, b.path));
  assert.equal(computeVersionIdFromFiles(sortedB60f, '1.0.0'), '1.0.0-b60fd5eb5264');

  const filesC5d6 = [
    { path: 'bridge/package.json', sha256: '45837ebdf8c94b47a60ef490a33b98145e7f689e4ac3724d88b6609e56a5ccd9' },
    { path: 'bridge/package-lock.json', sha256: 'a65034213dbc7e0125de1a7f8a43bef4e23d581ad37d574e0361d44a72436926' },
    { path: 'bridge/bridge-cli.cmd', sha256: '241882639d01bc1fb94d56e8e000f61b0ae0ce1bb6812edb3ce627b370bc302e' },
    { path: 'bridge/bridge-server.cmd', sha256: 'fbb323ae850670a2f71ca85d8a46497b0e4128ae45552b60fa1b2d1a85f24359' },
    { path: 'bridge/cli.mjs', sha256: '148b93b4f7d298ffb14ae7f68d8703fbfed0a82493eccd65b7fa8ccad38d7c39' },
    { path: 'bridge/core.mjs', sha256: '1c9ddc253a2eae2990c5181d51fff55ad5b91a0ef72b6ef2eb25d4b8ef3bef80' },
    { path: 'bridge/options.mjs', sha256: '19ba9df19ef5464060a41d0de647e8f492f1fcd5c5b4988e766460f50ee262af' },
    { path: 'bridge/reader.mjs', sha256: '1e7a2f97f036f0257ec730dee628778307b006f104387478d6eb30243db6c4c0' },
    { path: 'bridge/sddl-helper.mjs', sha256: '732d0e6c2bdf6033a4887ed39cef723f42503b1bf00bfa2721155ab9a5c8343f' },
    { path: 'bridge/sddl-worker.mjs', sha256: 'b807a7716727c779dbba05e2d2c77517f29db2a046de6e172fce879f9774f474' },
    { path: 'bridge/server.mjs', sha256: 'c9543f1537588d367b7aaac2007da0f0d98102535c6f0b7f7e451f90ebed0289' },
    { path: 'bridge/test.mjs', sha256: '469f1fcdb5b1dc8ed97797edcd0097b04ebe1c15fcebfa9060934a19c45d50b8' },
    { path: 'schema/bridge-output.schema.json', sha256: '1e996fd0b61651a98cfef6bb56d19a0eda53a93f1c6e0d354a35a51592f6176f' },
    { path: 'schema/common.schema.json', sha256: '957d2cf08c3ac3262b1eb80041515dc554ba321327adec23a3c704c33da44a30' },
    { path: 'schema/extensions/api-limits-v1.1.schema.json', sha256: '50005228c1fbe46720561ad5320d30b7f3db463b093f333941d2373351c47889' },
    { path: 'schema/hardware-snapshot.schema.json', sha256: '3dff0c1e6cb622f6b76ae667e4c9e82406f8061dce2ceeeffadf0d94775ebe87' },
    { path: 'schema/quotas-snapshot.schema.json', sha256: '7534e85baa4648ca1705d3f00ae269f7053665c338b46df7d66933f219c94f2c' },
  ];
  const sortedC5d6 = [...filesC5d6].sort((a, b) => wordSort(a.path, b.path));
  assert.equal(computeVersionIdFromFiles(sortedC5d6, '1.0.0'), '1.0.0-c5d62c0a7b44');

  // 3. Direct parity test against Common.ps1 on the current repository tree and on synthetic filename sets
  const nameSets = [
    [
      'bridge/package.json',
      'bridge/package-lock.json',
      'bridge/bridge-cli.cmd',
      'bridge/bridge-server.cmd',
      'bridge/sddl-helper.mjs',
      'bridge/sddl-worker.mjs',
      'bridge/server.mjs',
      'schema/bridge-output.schema.json',
      'schema/extensions/api-limits-v1.1.schema.json',
      'schema/read-diagnostics.schema.json',
    ],
    [
      'bridge/a.b.mjs',
      'bridge/a-b.mjs',
      'bridge/a_b.mjs',
      'bridge/a.mjs',
      'bridge/a-1.mjs',
      'bridge/a1.mjs',
      'bridge/package.json',
      'bridge/package-lock.json',
      'schema/x-1.json',
      'schema/x.1.json',
    ],
    [
      'bridge/alpha-beta.mjs',
      'bridge/alpha.beta.mjs',
      'bridge/alpha_beta.mjs',
      'bridge/cli.mjs',
      'bridge/cli-helper.mjs',
      'bridge/package.json',
      'bridge/package-lock.json',
      'schema/common.schema.json',
      'schema/common-ext.schema.json',
    ],
  ];

  const synthDirs = nameSets.map((set, idx) => {
    const dir = tempDir(`id-parity-set-${idx}-`);
    for (const rel of set) {
      const full = join(dir, ...rel.split('/'));
      mkdirSync(dirname(full), { recursive: true });
      writeFileSync(full, rel === 'bridge/package.json' ? '{"name":"wb","version":"1.0.0"}\n' : `content:${rel}\n`);
    }
    return { dir, nodeFiles: getManifestFiles(dir), nodeId: computeSourceVersionPlan(dir).id };
  });

  if (process.platform === 'win32') {
    const commonPs1 = join(here, 'Common.ps1');
    const psScript = [
      `$ErrorActionPreference = 'Stop'`,
      `. '${commonPs1.replaceAll("'", "''")}'`,
      `function Get-LegacyVersionId([string]$Dir) {`,
      `  $files = New-ManifestObject $Dir`,
      `  $idLines = $files | Where-Object { $_.path -match '^bridge/[^/]+\\.(mjs|cmd)$' -or $_.path -match '^bridge/package(-lock)?\\.json$' -or $_.path -match '^schema/([^/]+/)?[^/]+\\.json$' } | ForEach-Object { "$($_.path)\`t$($_.sha256)" }`,
      `  $bytes = [Text.Encoding]::UTF8.GetBytes(($idLines -join "\`n"))`,
      `  $hex = ([BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($bytes)) -replace '-', '').ToLowerInvariant().Substring(0, 12)`,
      `  $pkg = Get-Content -LiteralPath (Join-Path $Dir 'bridge\\package.json') -Raw | ConvertFrom-Json`,
      `  return [ordered]@{ id = "$($pkg.version)-$hex"; files = @(Get-ManifestFiles $Dir) }`,
      `}`,
      `$out = [ordered]@{`,
      `  currentTreeId = (Get-LegacyVersionId '${join(repo, 'telemetry').replaceAll("'", "''")}').id`,
      `  sets = @(${synthDirs.map(s => `(Get-LegacyVersionId '${s.dir.replaceAll("'", "''")}')`).join(', ')})`,
      `}`,
      `$out | ConvertTo-Json -Depth 5 -Compress`
    ].join('\n');
    const psJson = JSON.parse(execFileSync('pwsh', ['-NoProfile', '-Command', psScript], { encoding: 'utf8' }));
    const nodeCurrentPlan = computeSourceVersionPlan(join(repo, 'telemetry'));
    assert.equal(nodeCurrentPlan.id, psJson.currentTreeId, 'current tree version ID matches Common.ps1');
    for (let i = 0; i < synthDirs.length; i++) {
      assert.deepEqual(synthDirs[i].nodeFiles, psJson.sets[i].files, `set ${i} file sort order matches Common.ps1 Get-ManifestFiles`);
      assert.equal(synthDirs[i].nodeId, psJson.sets[i].id, `set ${i} version ID matches Common.ps1`);
    }
  }

  // 4. Updating over an installed version with identical contents returns already-present, does NOT create a new version,
  //    and preserves current.previous (the rollback target).
  const simBase = tempDir('noop-update-');
  const simRoot = join(simBase, 'bridge');
  const inst1 = installBridge({ sourceRoot: repo, installRoot: simRoot });
  assert.equal(inst1.exitCode, 0);
  assert.equal(inst1.report.action, 'installed');
  const vCurrent = inst1.report.current;
  // Seed a previous version id in current.json (simulating a pre-existing installation with previous = 1.0.0-c5d62c0a7b44)
  const vPrev = '1.0.0-c5d62c0a7b44';
  writeFileSync(join(simRoot, 'current.json'), JSON.stringify({
    current: vCurrent,
    previous: vPrev,
    installed_at: '2026-11-14T06:14:11.1825559Z',
  }, null, 2));

  const updDry = installBridge({ sourceRoot: repo, installRoot: simRoot, dryRun: true });
  assert.equal(updDry.exitCode, 0);
  assert.equal(updDry.report.action, 'already-present');
  assert.equal(updDry.report.current, vCurrent);
  assert.equal(updDry.report.previous, vPrev, 'dry-run update with identical content preserves previous version');

  const updReal = installBridge({ sourceRoot: repo, installRoot: simRoot });
  assert.equal(updReal.exitCode, 0);
  assert.equal(updReal.report.action, 'already-present');
  assert.equal(updReal.report.current, vCurrent);
  assert.equal(updReal.report.previous, vPrev, 'real update with identical content preserves previous version');
  assert.deepEqual(readdirSync(join(simRoot, 'versions')), [vCurrent], 'no duplicate version directory created');

  // 5. Existing version under a legacy directory name (e.g. 1.0.0-aaaaaaaaaaaa) is reused by findExistingVersionWithSameFiles
  //    in both --dry-run and real install when all manifest files match, and NOT reused in either when a fixture file differs.
  const legacyId = '1.0.0-aaaaaaaaaaaa';
  const legacyDir = join(simRoot, 'versions', legacyId);
  renameSync(join(simRoot, 'versions', vCurrent), legacyDir);
  const legacyManifestPath = join(legacyDir, 'manifest.json');
  const legacyManifest = JSON.parse(readFileSync(legacyManifestPath, 'utf8'));
  legacyManifest.id = legacyId;
  writeFileSync(legacyManifestPath, JSON.stringify(legacyManifest, null, 2), 'utf8');
  writeFileSync(join(simRoot, 'current.json'), JSON.stringify({
    current: legacyId,
    previous: vPrev,
    installed_at: '2026-11-14T06:14:11.1825559Z',
  }, null, 2));

  const legacyDry = installBridge({ sourceRoot: repo, installRoot: simRoot, dryRun: true });
  assert.equal(legacyDry.exitCode, 0);
  assert.equal(legacyDry.report.action, 'already-present', 'dry-run reuses legacy version when all files match');
  assert.equal(legacyDry.report.current, legacyId);
  assert.equal(legacyDry.report.previous, vPrev);

  const legacyReal = installBridge({ sourceRoot: repo, installRoot: simRoot });
  assert.equal(legacyReal.exitCode, 0);
  assert.equal(legacyReal.report.action, 'already-present', 'real install reuses legacy version when all files match');
  assert.equal(legacyReal.report.current, legacyId);
  assert.equal(legacyReal.report.previous, vPrev);
  assert.deepEqual(readdirSync(join(simRoot, 'versions')), [legacyId], 'no second version created when all files match');

  // Modify a non-ID file (fixture) in a copy of source: neither --dry-run nor real install may reuse legacyId
  const modFixtureSrc = join(simBase, 'src-mod-fixture');
  mkdirSync(join(modFixtureSrc, 'telemetry'), { recursive: true });
  for (const d of ['bridge', 'schema', 'fixtures']) {
    fs.cpSync(join(repo, 'telemetry', d), join(modFixtureSrc, 'telemetry', d), { recursive: true });
  }
  const modFixtureFile = join(modFixtureSrc, 'telemetry', 'fixtures', 'manifest.json');
  writeFileSync(modFixtureFile, readFileSync(modFixtureFile, 'utf8') + '\n');

  const divDry = installBridge({ sourceRoot: modFixtureSrc, installRoot: simRoot, dryRun: true });
  assert.equal(divDry.exitCode, 0);
  assert.equal(divDry.report.action, 'installed', 'dry-run does not reuse legacy version when a fixture file changed');
  assert.equal(divDry.report.current, vCurrent);
  assert.equal(divDry.report.previous, legacyId);

  const divReal = installBridge({ sourceRoot: modFixtureSrc, installRoot: simRoot });
  assert.equal(divReal.exitCode, 0);
  assert.equal(divReal.report.action, 'installed', 'real install matches dry-run when a fixture file changed');
  assert.equal(divReal.report.current, divDry.report.current);
  assert.equal(divReal.report.previous, divDry.report.previous);
});

// ---------- Review finding 2 (MAJOR-2 & MINOR-4): Client config permissions (Windows DACL / POSIX mode) and symlink preservation ----------
test('client config replacement preserves Windows protected DACL, POSIX mode/owner, and edits symlink target while keeping the symlink', () => {
  // 1. Windows protected DACL preservation across register, update, and remove
  if (process.platform === 'win32') {
    const base = tempDir('win-dacl-');
    const root1 = join(base, 'bridge1');
    const root2 = join(base, 'bridge2');
    const home = join(base, 'home');
    mkdirSync(root1, { recursive: true });
    mkdirSync(root2, { recursive: true });
    writeFileSync(join(root1, 'widgets-bridge-server.cmd'), '@echo off\r\n');
    writeFileSync(join(root2, 'widgets-bridge-server.cmd'), '@echo off\r\n');
    mkdirSync(join(home, '.codex'), { recursive: true });

    const claudePath = join(home, '.claude.json');
    const codexPath = join(home, '.codex', 'config.toml');
    writeFileSync(claudePath, '{\n  "mcpServers": {}\n}\n');
    writeFileSync(codexPath, 'model = "o3"\n');

    const sid = getCurrentUserSid();
    assert.ok(sid, 'current user SID resolved');
    // Set protected DACL with ONLY current user FullControl (no inherited Authenticated Users / Users ACEs)
    execFileSync('icacls.exe', [claudePath, '/inheritance:r', '/grant:r', `*${sid}:F`], { stdio: 'ignore', windowsHide: true });
    execFileSync('icacls.exe', [codexPath, '/inheritance:r', '/grant:r', `*${sid}:F`], { stdio: 'ignore', windowsHide: true });

    const claudeSddlBefore = querySddlSync(claudePath);
    const codexSddlBefore = querySddlSync(codexPath);
    assert.ok(claudeSddlBefore && claudeSddlBefore.includes('D:PAI('), `expected protected DACL (D:PAI), got ${claudeSddlBefore}`);
    assert.ok(codexSddlBefore && codexSddlBefore.includes('D:PAI('), `expected protected DACL (D:PAI), got ${codexSddlBefore}`);

    // Register with root1
    const reg1 = registerClients({ installRoot: root1, homeDir: home });
    assert.equal(reg1.exitCode, 0);
    assert.equal(querySddlSync(claudePath), claudeSddlBefore, 'claude.json protected DACL preserved after register');
    assert.equal(querySddlSync(codexPath), codexSddlBefore, 'config.toml protected DACL preserved after register');
    // Backup file also preserves protected DACL
    const claudeBackup = reg1.report.clients.find(c => c.client === 'claude-code').backup;
    assert.ok(claudeBackup && existsSync(claudeBackup));
    assert.equal(querySddlSync(claudeBackup), claudeSddlBefore, 'backup file also has protected DACL');

    // Update with root2
    const reg2 = registerClients({ installRoot: root2, homeDir: home });
    assert.equal(reg2.exitCode, 0);
    assert.equal(querySddlSync(claudePath), claudeSddlBefore, 'claude.json protected DACL preserved after update');
    assert.equal(querySddlSync(codexPath), codexSddlBefore, 'config.toml protected DACL preserved after update');

    // Remove registration
    const rem = registerClients({ installRoot: root2, homeDir: home, remove: true });
    assert.equal(rem.exitCode, 0);
    assert.equal(querySddlSync(claudePath), claudeSddlBefore, 'claude.json protected DACL preserved after remove');
    assert.equal(querySddlSync(codexPath), codexSddlBefore, 'config.toml protected DACL preserved after remove');
  }

  // 1b. Backup ACL failure (MINOR-2): newConfigBackup fails closed and deletes the backup if copyFileAclSync fails,
  //     and invokeClientAdapter removes newBackup if writeBytesFn throws an exception.
  {
    const base = tempDir('backup-acl-fail-');
    const cfg = join(base, '.claude.json');
    const initial = '{\n  "mcpServers": {}\n}\n';
    writeFileSync(cfg, initial);

    assert.throws(
      () => newConfigBackup(cfg, { platform: 'win32', copyFileAclSyncFn: () => false }),
      /Failed to preserve security descriptor on backup file/
    );
    assert.deepEqual(
      readdirSync(base).filter(f => f.includes('.bak-widgets-bridge-')),
      [],
      'unprotected backup file must be deleted when copyFileAclSync fails in newConfigBackup'
    );

    const adapter = {
      id: 'claude-code',
      format: 'json',
      path: cfg,
      presenceDir: null,
      requireFile: true,
      entry: { type: 'stdio', command: 'C:\\bridge\\widgets-bridge-server.cmd', args: [] },
    };
    const repAclFail = invokeClientAdapter({
      adapter,
      name: 'widgets-bridge',
      launcher: 'C:\\bridge\\widgets-bridge-server.cmd',
      platform: 'win32',
      copyFileAclSyncFn: () => false,
    });
    assert.equal(repAclFail.status, 'error');
    assert.match(repAclFail.detail, /Failed to preserve security descriptor on backup file/);
    assert.equal(repAclFail.backup, null);
    assert.equal(readFileSync(cfg, 'utf8'), initial);
    assert.deepEqual(
      readdirSync(base).filter(f => f.includes('.bak-widgets-bridge-')),
      [],
      'no backup left behind when backup ACL copy fails in invokeClientAdapter'
    );

    const repWriteThrow = invokeClientAdapter({
      adapter,
      name: 'widgets-bridge',
      launcher: 'C:\\bridge\\widgets-bridge-server.cmd',
      platform: 'win32',
      copyFileAclSyncFn: () => true,
      writeBytesFn: () => { throw new Error('Failed to preserve security descriptor on config file'); },
    });
    assert.equal(repWriteThrow.status, 'error');
    assert.match(repWriteThrow.detail, /Failed to preserve security descriptor on config file/);
    assert.equal(repWriteThrow.backup, null);
    assert.equal(readFileSync(cfg, 'utf8'), initial);
    assert.deepEqual(
      readdirSync(base).filter(f => f.includes('.bak-widgets-bridge-')),
      [],
      'backup created before a throwing writeBytesFn must be deleted'
    );
  }

  // 2. POSIX mode (0600) and uid/gid preservation (verified via fs hooks on all platforms and real fs on POSIX)
  {
    const base = tempDir('posix-mode-');
    const cfg = join(base, '.claude.json');
    writeFileSync(cfg, '{\n  "mcpServers": {}\n}\n', { mode: 0o600 });
    if (process.platform !== 'win32') chmodSync(cfg, 0o600);

    const origLstat = fs.lstatSync;
    const origChmod = fs.chmodSync;
    const origChown = fs.chownSync;
    const chmodCalls = [];
    const chownCalls = [];
    fs.lstatSync = function (p, opts) {
      const st = origLstat.call(this, p, opts);
      if (st && resolve(String(p)) === resolve(cfg)) {
        st.mode = 0o100600;
        st.uid = 501;
        st.gid = 20;
      }
      return st;
    };
    fs.chmodSync = function (p, mode) {
      chmodCalls.push({ path: resolve(String(p)), mode: mode & 0o7777 });
      return origChmod.call(this, p, mode);
    };
    fs.chownSync = function (p, uid, gid) {
      chownCalls.push({ path: resolve(String(p)), uid, gid });
      return origChown.call(this, p, uid, gid);
    };
    syncBuiltinESMExports();
    try {
      const adapter = {
        id: 'claude-code',
        format: 'json',
        path: cfg,
        presenceDir: null,
        requireFile: true,
        entry: { type: 'stdio', command: '/Users/alice/bridge/widgets-bridge-server', args: [] },
      };
      const rep = invokeClientAdapter({
        adapter,
        name: 'widgets-bridge',
        launcher: '/Users/alice/bridge/widgets-bridge-server',
        platform: 'darwin',
      });
      assert.equal(rep.status, 'registered');
      assert.equal(rep.applied, true);
      assert.ok(chmodCalls.some(c => c.path.startsWith(resolve(cfg) + '.tmp-wb-') && c.mode === 0o600), 'tmp file chmodded to 0600 before rename');
      assert.ok(chownCalls.some(c => c.path.startsWith(resolve(cfg) + '.tmp-wb-') && c.uid === 501 && c.gid === 20), 'tmp file chowned to 501:20 before rename');
      assert.ok(chmodCalls.some(c => c.path === resolve(rep.backup) && c.mode === 0o600), 'backup file chmodded to 0600');
    } finally {
      fs.lstatSync = origLstat;
      fs.chmodSync = origChmod;
      fs.chownSync = origChown;
      syncBuiltinESMExports();
    }
    if (process.platform !== 'win32') {
      assert.equal(statSync(cfg).mode & 0o7777, 0o600);
    }
  }

  // 3. Symlinked client config: edits target file and keeps the symlink intact
  {
    const base = tempDir('symlink-cfg-');
    const dotfiles = join(base, 'dotfiles');
    const home = join(base, 'home');
    mkdirSync(dotfiles, { recursive: true });
    mkdirSync(join(home, '.codex'), { recursive: true });
    const targetToml = join(dotfiles, 'config.toml');
    const linkToml = join(home, '.codex', 'config.toml');
    const initialToml = 'model = "o3"\n';
    writeFileSync(targetToml, initialToml);

    let realSymlinkCreated = false;
    try {
      symlinkSync(targetToml, linkToml, 'file');
      realSymlinkCreated = true;
    } catch {
      // On Windows without elevation/Developer Mode file symlinks throw EPERM; simulate the symlink at linkToml -> targetToml
      writeFileSync(linkToml, 'SYMLINK_PLACEHOLDER_DO_NOT_OVERWRITE');
    }

    const origLstat = fs.lstatSync;
    const origStat = fs.statSync;
    const origRealpath = fs.realpathSync;
    const origReadlink = fs.readlinkSync;
    const origReadFile = fs.readFileSync;
    const origRename = fs.renameSync;
    let linkOverwrittenByRename = false;

    if (!realSymlinkCreated) {
      const isLink = p => resolve(String(p)) === resolve(linkToml);
      fs.lstatSync = function (p, opts) {
        if (isLink(p) && !linkOverwrittenByRename) {
          const st = origLstat.call(this, linkToml, opts);
          if (st) st.isSymbolicLink = () => true;
          return st;
        }
        return origLstat.call(this, p, opts);
      };
      fs.statSync = function (p, opts) {
        if (isLink(p) && !linkOverwrittenByRename) return origStat.call(this, targetToml, opts);
        return origStat.call(this, p, opts);
      };
      fs.realpathSync = Object.assign(function (p, opts) {
        if (isLink(p) && !linkOverwrittenByRename) return targetToml;
        return origRealpath.call(this, p, opts);
      }, { native: origRealpath.native });
      fs.readlinkSync = function (p, opts) {
        if (isLink(p) && !linkOverwrittenByRename) return targetToml;
        return origReadlink.call(this, p, opts);
      };
      fs.readFileSync = function (p, ...rest) {
        if (isLink(p) && !linkOverwrittenByRename) return origReadFile.call(this, targetToml, ...rest);
        return origReadFile.call(this, p, ...rest);
      };
      fs.renameSync = function (oldP, newP) {
        if (isLink(newP)) linkOverwrittenByRename = true;
        return origRename.call(this, oldP, newP);
      };
      syncBuiltinESMExports();
    }

    try {
      assert.equal(resolveWriteTargetPath(linkToml), targetToml);
      const launcher = '/Users/alice/Library/Application Support/DesktopWidgets/bridge/widgets-bridge-server';
      const adapter = getClientAdapters(home, null, 'widgets-bridge', launcher, 'darwin').find(a => a.id === 'codex');
      const repReg = invokeClientAdapter({
        adapter,
        name: 'widgets-bridge',
        launcher,
        platform: 'darwin',
      });
      assert.equal(repReg.status, 'registered');
      assert.equal(repReg.applied, true);
      assert.equal(linkOverwrittenByRename, false, 'symlink itself must never be replaced by renameSync');
      assert.equal(fs.lstatSync(linkToml).isSymbolicLink(), true, 'config path remains a symbolic link after registration');
      assert.ok(origReadFile(targetToml, 'utf8').includes(`[mcp_servers.widgets-bridge]`), 'target file in dotfiles received the registration');

      const repRem = invokeClientAdapter({
        adapter,
        name: 'widgets-bridge',
        launcher,
        remove: true,
        platform: 'darwin',
      });
      assert.equal(repRem.status, 'removed');
      assert.equal(fs.lstatSync(linkToml).isSymbolicLink(), true, 'config path remains a symbolic link after removal');
      assert.equal(origReadFile(targetToml, 'utf8'), initialToml, 'target file in dotfiles restored byte-for-byte');
    } finally {
      if (!realSymlinkCreated) {
        fs.lstatSync = origLstat;
        fs.statSync = origStat;
        fs.realpathSync = origRealpath;
        fs.readlinkSync = origReadlink;
        fs.readFileSync = origReadFile;
        fs.renameSync = origRename;
        syncBuiltinESMExports();
      }
    }
  }
});

// ---------- Review finding 3 (MAJOR-3): Node tests for concurrent client writes, self-rollback of own edit only, and 9b capabilities ----------
test('Node registration concurrency guards (race-a..race-f) and self-rollback of own failed edit only', () => {
  const launcher = '/Users/alice/Library/Application Support/DesktopWidgets/bridge/widgets-bridge-server';
  const name = 'widgets-bridge';
  const startJson = '{\n  "mcpServers": {\n    "keep": { "command": "k" }\n  }\n}\n';
  const clientJson = '{\n  "mcpServers": {\n    "client-new": { "command": "c" }\n  }\n}\n';

  const makeRaceHome = prefix => {
    const h = tempDir(prefix);
    mkdirSync(join(h, '.kimi-code'), { recursive: true });
    mkdirSync(join(h, '.codex'), { recursive: true });
    return h;
  };
  const getAdapter = (h, id) => getClientAdapters(h, null, name, launcher, 'darwin').find(a => a.id === id);

  // (a) Client saves its own file right after our replace: that save must survive, status error ("not restored"), backup keeps original
  {
    const h = makeRaceHome('race-a-');
    const p = join(h, '.kimi-code', 'mcp.json');
    writeFileSync(p, startJson);
    let calls = 0;
    const writeBytesFn = (filePath, bytes, opts) => {
      calls++;
      const wrote = writeAtomicBytes(filePath, bytes, opts);
      if (calls === 1 && wrote) writeFileSync(filePath, clientJson);
      return wrote;
    };
    const rep = invokeClientAdapter({ adapter: getAdapter(h, 'kimi-code'), name, launcher, platform: 'darwin', writeBytesFn });
    assert.equal(rep.status, 'error');
    assert.equal(rep.applied, false);
    assert.equal(readFileSync(p, 'utf8'), clientJson, 'client save after write must not be overwritten by rollback');
    assert.match(rep.detail, /not restored/);
    assert.match(rep.detail, /backup:/);
    const baks = readdirSync(dirname(p)).filter(f => f.includes('.bak-widgets-bridge-'));
    assert.equal(baks.length, 1);
    assert.equal(readFileSync(join(dirname(p), baks[0]), 'utf8'), startJson);
  }

  // (b) File did not exist before our write; client creates/overwrites it right after our write: must not be deleted
  {
    const h = makeRaceHome('race-b-');
    const p = join(h, '.codex', 'config.toml');
    const clientToml = 'model = "client"\n';
    let calls = 0;
    const writeBytesFn = (filePath, bytes, opts) => {
      calls++;
      const wrote = writeAtomicBytes(filePath, bytes, opts);
      if (calls === 1 && wrote) writeFileSync(filePath, clientToml);
      return wrote;
    };
    const rep = invokeClientAdapter({ adapter: getAdapter(h, 'codex'), name, launcher, platform: 'darwin', writeBytesFn });
    assert.equal(rep.status, 'error');
    assert.equal(existsSync(p), true, 'client-created file must not be deleted');
    assert.equal(readFileSync(p, 'utf8'), clientToml);
    assert.match(rep.detail, /not restored/);
  }

  // (c1) Own failed edit (written file fails verification and still equals our bytes): original content IS restored
  {
    const h = makeRaceHome('race-c1-');
    const p = join(h, '.kimi-code', 'mcp.json');
    writeFileSync(p, startJson);
    const brokenEditJson = () => ({ status: 'registered', bytes: B('{}'), changed: true });
    const rep = invokeClientAdapter({
      adapter: getAdapter(h, 'kimi-code'),
      name,
      launcher,
      platform: 'darwin',
      editJsonFn: brokenEditJson,
    });
    assert.equal(rep.status, 'error');
    assert.equal(readFileSync(p, 'utf8'), startJson, 'own failed edit must restore original content');
    assert.match(rep.detail, /original content was restored/);
  }

  // (c2) Own failed edit of an empty existing file restores the 0-byte file
  {
    const h = makeRaceHome('race-c2-');
    const p = join(h, '.kimi-code', 'mcp.json');
    writeFileSync(p, '');
    const brokenEditJson = () => ({ status: 'registered', bytes: B('{}'), changed: true });
    const rep = invokeClientAdapter({
      adapter: getAdapter(h, 'kimi-code'),
      name,
      launcher,
      platform: 'darwin',
      editJsonFn: brokenEditJson,
    });
    assert.equal(rep.status, 'error');
    assert.equal(existsSync(p), true);
    assert.equal(statSync(p).size, 0, 'empty existing file restored to 0 bytes');
    assert.match(rep.detail, /original content was restored/);
  }

  // (c3) Own failed edit of a non-existent file removes the newly created broken file
  {
    const h = makeRaceHome('race-c3-');
    const p = join(h, '.kimi-code', 'mcp.json');
    const brokenEditJson = () => ({ status: 'registered', bytes: B('{}'), changed: true });
    const rep = invokeClientAdapter({
      adapter: getAdapter(h, 'kimi-code'),
      name,
      launcher,
      platform: 'darwin',
      editJsonFn: brokenEditJson,
    });
    assert.equal(rep.status, 'error');
    assert.equal(existsSync(p), false, 'newly created file removed when own edit fails verification');
    assert.match(rep.detail, /original content was restored/);
  }

  // (c4) Own edit fails verification AND client writes its own file right before the rollback writeAtomicBytes call:
  //      { guard: stillOurs } in rollback writeBytesFn must prevent overwriting the client's concurrent save.
  {
    const h = makeRaceHome('race-c4-');
    const p = join(h, '.kimi-code', 'mcp.json');
    writeFileSync(p, startJson);
    const brokenEditJson = () => ({ status: 'registered', bytes: B('{}'), changed: true });
    let calls = 0;
    const writeBytesFn = (filePath, bytes, opts) => {
      calls++;
      if (calls === 2) {
        // Client saves its config between stillOurs() check and writeAtomicBytes replacement during rollback
        writeFileSync(filePath, clientJson);
      }
      return writeAtomicBytes(filePath, bytes, opts);
    };
    const rep = invokeClientAdapter({
      adapter: getAdapter(h, 'kimi-code'),
      name,
      launcher,
      platform: 'darwin',
      editJsonFn: brokenEditJson,
      writeBytesFn,
    });
    assert.equal(calls, 2, 'rollback writeBytesFn was invoked');
    assert.equal(rep.status, 'error');
    assert.equal(rep.applied, false);
    assert.equal(readFileSync(p, 'utf8'), clientJson, 'rollback guard must not overwrite client save made before rollback replace');
    assert.match(rep.detail, /not restored/);
    assert.match(rep.detail, /backup:/);
  }

  // (c5) Own edit fails verification AND client writes its own file between the verification read (after) and stillOurs():
  //      if (stillOurs()) must prevent rollback (both for an existing file and for a newly created file where rmSync would run).
  for (const existedInitially of [true, false]) {
    const h = makeRaceHome(`race-c5-${existedInitially ? 'existed' : 'new'}-`);
    const p = join(h, '.kimi-code', 'mcp.json');
    if (existedInitially) writeFileSync(p, startJson);
    const brokenEditJson = () => ({ status: 'registered', bytes: B('{}'), changed: true });
    const origReadFile = fs.readFileSync;
    let seenBrokenRead = false;
    fs.readFileSync = function (filePath, ...rest) {
      const content = origReadFile.call(this, filePath, ...rest);
      if (!seenBrokenRead && resolve(String(filePath)) === resolve(p) && Buffer.isBuffer(content) && content.equals(B('{}'))) {
        seenBrokenRead = true;
        // Right after invokeClientAdapter reads `after` (`{}`) for verification, client saves its own config
        writeFileSync(p, clientJson);
      }
      return content;
    };
    syncBuiltinESMExports();
    let writeCalls = 0;
    const writeBytesFn = (filePath, bytes, opts) => {
      writeCalls++;
      return writeAtomicBytes(filePath, bytes, opts);
    };
    try {
      const rep = invokeClientAdapter({
        adapter: getAdapter(h, 'kimi-code'),
        name,
        launcher,
        platform: 'darwin',
        editJsonFn: brokenEditJson,
        writeBytesFn,
      });
      assert.equal(writeCalls, 1, 'stillOurs() must block the rollback call when file already changed after verification read');
      assert.equal(rep.status, 'error');
      assert.equal(rep.applied, false);
      assert.equal(existsSync(p), true, 'client file must not be deleted by rmSync when existedInitially=false');
      assert.equal(origReadFile(p, 'utf8'), clientJson, 'client file must remain intact');
      assert.match(rep.detail, /not restored/);
    } finally {
      fs.readFileSync = origReadFile;
      syncBuiltinESMExports();
    }
  }

  // (d) Client saves its own file right after our write, keeping our entry: accepted without error and untouched
  {
    const h = makeRaceHome('race-d-');
    const p = join(h, '.kimi-code', 'mcp.json');
    writeFileSync(p, startJson);
    const withOurs = JSON.stringify({
      mcpServers: {
        'client-new': { command: 'c' },
        'widgets-bridge': { command: launcher, args: [], startupTimeoutMs: 20000, toolTimeoutMs: 30000 },
      },
    }, null, 2) + '\n';
    let calls = 0;
    const writeBytesFn = (filePath, bytes, opts) => {
      calls++;
      const wrote = writeAtomicBytes(filePath, bytes, opts);
      if (calls === 1 && wrote) writeFileSync(filePath, withOurs);
      return wrote;
    };
    const rep = invokeClientAdapter({ adapter: getAdapter(h, 'kimi-code'), name, launcher, platform: 'darwin', writeBytesFn });
    assert.equal(rep.status, 'registered');
    assert.equal(rep.applied, true);
    assert.equal(readFileSync(p, 'utf8'), withOurs);
    assert.match(rep.detail, /changed by another program/);
  }

  // (e) Client saves its file BEFORE our replace: guard in writeAtomicBytes sees it, drops stale backup, re-reads and merges
  {
    const h = makeRaceHome('race-e-');
    const p = join(h, '.kimi-code', 'mcp.json');
    writeFileSync(p, startJson);
    let calls = 0;
    const writeBytesFn = (filePath, bytes, opts) => {
      calls++;
      if (calls === 1) writeFileSync(filePath, clientJson);
      return writeAtomicBytes(filePath, bytes, opts);
    };
    const rep = invokeClientAdapter({ adapter: getAdapter(h, 'kimi-code'), name, launcher, platform: 'darwin', writeBytesFn });
    assert.equal(rep.status, 'registered');
    assert.equal(rep.applied, true);
    const parsed = JSON.parse(readFileSync(p, 'utf8'));
    assert.equal(parsed.mcpServers['client-new'].command, 'c', 'client concurrent save before replace was merged');
    assert.equal(parsed.mcpServers['widgets-bridge'].command, launcher, 'our entry was merged on top');
    const baks = readdirSync(dirname(p)).filter(f => f.includes('.bak-widgets-bridge-'));
    assert.equal(baks.length, 1, 'stale backup dropped, only fresh backup kept');
    assert.equal(readFileSync(join(dirname(p), baks[0]), 'utf8'), clientJson);
  }

  // (f) EPERM/EBUSY retry in writeAtomicBytes: file locked on attempt 1, then client saves before retry attempt 2.
  //     Guard in writeAtomicBytes runs before EVERY retry attempt so client-new is never clobbered.
  {
    const h = makeRaceHome('race-f-');
    const p = join(h, '.kimi-code', 'mcp.json');
    writeFileSync(p, startJson);
    const origRename = fs.renameSync;
    let renameAttempts = 0;
    fs.renameSync = function (oldP, newP) {
      if (resolve(String(newP)) === resolve(p)) {
        renameAttempts++;
        if (renameAttempts === 1) {
          // Simulate antivirus/indexer holding the file on attempt 1, followed by client saving its file during the retry wait
          writeFileSync(p, clientJson);
          const err = new Error('EBUSY');
          err.code = 'EBUSY';
          throw err;
        }
      }
      return origRename.call(this, oldP, newP);
    };
    syncBuiltinESMExports();
    try {
      const rep = invokeClientAdapter({ adapter: getAdapter(h, 'kimi-code'), name, launcher, platform: 'darwin' });
      assert.equal(rep.status, 'registered');
      assert.equal(rep.applied, true);
      const parsed = JSON.parse(readFileSync(p, 'utf8'));
      assert.equal(parsed.mcpServers['client-new'].command, 'c', 'client save during EBUSY retry survived');
      assert.equal(parsed.mcpServers['widgets-bridge'].command, launcher, 'widgets-bridge merged after EBUSY retry');
    } finally {
      fs.renameSync = origRename;
      syncBuiltinESMExports();
    }
  }

  // Also test decodeTomlString and editTomlMcpServer with \UXXXXXXXX escape sequence
  {
    const escapedLauncher = '/Users/alice/bridge/widgets-\U00000062ridge-server';
    assert.equal(decodeTomlString('"/Users/alice/bridge/widgets-\\U00000062ridge-server"'), '/Users/alice/bridge/widgets-bridge-server');
    const tomlWithUpperU = '[mcp_servers.widgets-bridge]\ncommand = "/Users/alice/Library/Application Support/DesktopWidgets/bridge/widgets-\\U00000062ridge-server"\nargs = []\n';
    const desired = { command: launcher, args: [], startup_timeout_sec: 20, tool_timeout_sec: 30 };
    assert.equal(editTomlMcpServer({ bytes: B(tomlWithUpperU), name, desired, launcher, platform: 'darwin' }).status, 'already');
    assert.equal(editTomlMcpServer({ bytes: B(tomlWithUpperU), name, desired, launcher, remove: true, platform: 'darwin' }).status, 'removed');
  }
});

test('synthetic version capability detection (9b) in Node: getBridgeContract, getBridgeCapabilities and writeDiscovery', () => {
  const synRoot = tempDir('synth-cap-');
  const synId = '1.0.0-aaaaaaaaaaaa';
  const synDir = join(synRoot, 'versions', synId);
  mkdirSync(join(synDir, 'bridge'), { recursive: true });
  mkdirSync(join(synDir, 'schema'), { recursive: true });
  writeFileSync(join(synDir, 'schema', 'bridge-output.schema.json'), readFileSync(join(repo, 'telemetry', 'schema', 'bridge-output.schema.json')));
  writeFileSync(join(synDir, 'manifest.json'), JSON.stringify({ id: synId, version: '1.0.0', files: [] }));
  writeFileSync(join(synRoot, 'current.json'), JSON.stringify({ current: synId, previous: null, installed_at: '2026-01-01T00:00:00Z' }));

  // 1. Old version: 'facts' only in a comment, no api_limits extension, no diagnostics
  writeFileSync(join(synDir, 'bridge', 'core.mjs'), 'export const x = 1;\n');
  writeFileSync(join(synDir, 'bridge', 'reader.mjs'), "export const FILES = { hardware: 'hardware-snapshot.json', quotas: 'quotas-snapshot.json' };\n");
  writeFileSync(join(synDir, 'bridge', 'options.mjs'), "// 'facts' is mentioned only in a comment\nexport const a = 1;\n");
  writeDiscovery(synRoot, synId, { platform: 'darwin', env: { HOME: '/Users/alice' } });
  let ds = JSON.parse(readFileSync(join(synRoot, 'discovery.json'), 'utf8'));
  assert.equal(ds.capabilities.facts, false);
  assert.equal(ds.capabilities.api_limits, false);
  assert.equal(ds.capabilities.read_diagnostics, false);
  assert.equal('facts' in ds.commands, false);
  assert.equal('diagnose' in ds.commands, false);
  assert.equal(ds.telemetry_contract.api_limits_extension, null);
  assert.deepEqual(ds.data.map(d => d.key), ['subscription_quotas', 'hardware_state']);

  // 2. Extension in core.mjs without reader support -> api_limits capability stays false
  writeFileSync(join(synDir, 'bridge', 'core.mjs'), "const e = { schema_extension: 'api-limits/1.1.0' };\n");
  writeDiscovery(synRoot, synId, { platform: 'darwin', env: { HOME: '/Users/alice' } });
  ds = JSON.parse(readFileSync(join(synRoot, 'discovery.json'), 'utf8'));
  assert.equal(ds.telemetry_contract.api_limits_extension, 'api-limits/1.1.0');
  assert.equal(ds.capabilities.api_limits, false);
  assert.deepEqual(ds.data.map(d => d.key), ['subscription_quotas', 'hardware_state']);

  // 3. Reader support + facts subcommand added, still no diagnostics
  writeFileSync(join(synDir, 'bridge', 'reader.mjs'), "export const FILES = { hardware: 'hardware-snapshot.json', quotas: 'quotas-snapshot.json', api: 'api-balances-snapshot.json' };\n");
  writeFileSync(join(synDir, 'bridge', 'options.mjs'), "if (cli && i === 0 && flag === 'facts') continue;\n");
  writeDiscovery(synRoot, synId, { platform: 'darwin', env: { HOME: '/Users/alice' } });
  ds = JSON.parse(readFileSync(join(synRoot, 'discovery.json'), 'utf8'));
  assert.equal(ds.capabilities.facts, true);
  assert.equal(ds.capabilities.api_limits, true);
  assert.equal(ds.capabilities.read_diagnostics, false);
  assert.ok(ds.commands.facts.endsWith('/widgets-bridge" facts --json'));
  assert.equal('diagnose' in ds.commands, false);
  assert.deepEqual(ds.commands.mcp.tools, ['get_telemetry_and_quotas']);
  assert.deepEqual(ds.data.map(d => d.key), ['subscription_quotas', 'hardware_state', 'api_limits']);

  // 4. Diagnostics module, schema and subcommand added
  writeFileSync(join(synDir, 'bridge', 'diagnostics.mjs'), 'export const x = 1;\n');
  writeFileSync(join(synDir, 'schema', 'read-diagnostics.schema.json'), readFileSync(join(repo, 'telemetry', 'schema', 'read-diagnostics.schema.json')));
  writeFileSync(join(synDir, 'bridge', 'options.mjs'), "if (cli && i === 0 && flag === 'facts') continue;\nif (cli && i === 0 && flag === 'diagnose') { options.command = 'diagnose'; continue; }\n");
  writeDiscovery(synRoot, synId, { platform: 'darwin', env: { HOME: '/Users/alice' } });
  ds = JSON.parse(readFileSync(join(synRoot, 'discovery.json'), 'utf8'));
  assert.equal(ds.capabilities.read_diagnostics, true);
  assert.ok(ds.commands.diagnose.endsWith('/widgets-bridge" diagnose --json'));
  assert.deepEqual(ds.commands.mcp.tools, ['get_telemetry_and_quotas', 'get_read_diagnostics']);
});

// ---------- Review findings 5 & 6 (MINOR-1, MINOR-2, MINOR-3): install-bridge.sh subcommands, ps -ww on macOS, no PS dependency ----------
test('install-bridge.sh install/update subcommands, macOS ps -ww untruncated process detection, and independence from Registration.ps1', () => {
  // 1. MINOR-1 & MAJOR-1: root .gitattributes pins *.sh to LF and install-bridge.sh places "$@" before --source-root
  const gitattributesPath = join(repo, '.gitattributes');
  assert.equal(existsSync(gitattributesPath), true, 'root .gitattributes exists');
  const gitattributesText = readFileSync(gitattributesPath, 'utf8');
  assert.match(gitattributesText, /^\*\.sh\s+text\s+eol=lf$/m, '.gitattributes pins *.sh to LF line endings');
  const shText = readFileSync(join(here, 'install-bridge.sh'), 'utf8');
  if (process.platform !== 'win32') {
    assert.ok(!shText.includes('\r\n'), 'install-bridge.sh uses LF line endings on POSIX');
  } else if (existsSync(join(repo, '.git'))) {
    const indexedSh = execFileSync('git', ['-C', repo, 'show', ':telemetry/packaging/install-bridge.sh'], { encoding: 'utf8' });
    assert.ok(!indexedSh.includes('\r\n'), 'install-bridge.sh is stored with LF line endings in Git index');
  }
  assert.ok(shText.replaceAll('\r\n', '\n').includes('exec "$NODE_BIN" "$SCRIPT_DIR/installer.mjs" "$@" --source-root "$REPO_ROOT"'), 'install-bridge.sh passes "$@" before --source-root');

  for (const argv of [
    ['install', '--source-root', repo, '--dry-run'],
    ['update', '--source-root', repo, '--register-clients', '--dry-run'],
    ['--source-root', repo, 'install', '--dry-run'],
    ['--source-root', repo, 'update', '--register-clients', '--dry-run'],
  ]) {
    const parsed = parseCliArgs(argv);
    assert.ok(parsed.command === 'install' || parsed.command === 'update');
    assert.equal(parsed.sourceRoot, repo);
    assert.equal(parsed.dryRun, true);
  }

  // Subprocess CLI verification with `update` and `install` subcommands (both before and after --source-root)
  const subBase = tempDir('subcmd-');
  for (const cmdArgs of [
    ['update', '--install-root', join(subBase, 'r1'), '--dry-run', '--source-root', repo],
    ['--source-root', repo, 'update', '--install-root', join(subBase, 'r2'), '--dry-run'],
    ['install', '--install-root', join(subBase, 'r3'), '--dry-run', '--source-root', repo],
    ['--source-root', repo, 'install', '--install-root', join(subBase, 'r4'), '--dry-run'],
  ]) {
    const out = JSON.parse(execFileSync(process.execPath, [join(here, 'installer.mjs'), ...cmdArgs], { encoding: 'utf8' }));
    assert.equal(out.dryRun, true);
    assert.equal(out.action, 'installed');
  }

  // 2. MINOR-3: macOS ps -ww -A -o args= and -o comm= prevent 79-column truncation when detecting running processes
  const psCalls = [];
  const longMacRoot = '/Users/alice/Library/Application Support/DesktopWidgets/bridge';
  const activeVer = '1.0.0-b60fd5eb5264';
  const longServerCmd = `/opt/homebrew/Cellar/node/22.14.0/bin/node ${longMacRoot}/versions/${activeVer}/bridge/server.mjs`;
  assert.ok(longServerCmd.length > 100, 'macOS command line exceeds 79 columns');

  const fakeExecFileSync = (cmd, args) => {
    psCalls.push([cmd, ...args]);
    const hasWw = args.includes('-ww');
    if (args.includes('comm=')) {
      const line = '/Applications/Claude.app/Contents/MacOS/claude';
      return (hasWw ? line : line.slice(0, 20)) + '\n';
    }
    if (args.includes('args=')) {
      return (hasWw ? longServerCmd : longServerCmd.slice(0, 79)) + '\n';
    }
    return '';
  };

  const runningClients = detectRunningClientProcesses('darwin', { execFileSyncFn: fakeExecFileSync });
  assert.deepEqual(runningClients, ['claude']);
  assert.deepEqual(psCalls[0], ['ps', '-ww', '-A', '-o', 'comm=']);

  const nodeLines = getRunningNodeCommandLines('darwin', { execFileSyncFn: fakeExecFileSync });
  assert.deepEqual(psCalls[1], ['ps', '-ww', '-A', '-o', 'args=']);
  assert.equal(nodeLines.length, 1);
  assert.ok(nodeLines[0].includes(`/versions/${activeVer}/`), 'full command line preserved past 79 columns');

  // Verify uninstallBridge defers removal of an in-use version on macOS when command line is > 79 chars
  const toPosix = p => (process.platform === 'win32' && /^[A-Za-z]:\\/.test(p) ? p.slice(2).replaceAll('\\', '/') : p);
  const macUnBase = tempDir('mac-inuse-');
  const macUnRootWin = join(macUnBase, 'Users', 'alice', 'Library', 'Application Support', 'DesktopWidgets', 'bridge');
  const macUnRoot = toPosix(macUnRootWin);
  const vDirWin = join(macUnRootWin, 'versions', activeVer);
  mkdirSync(vDirWin, { recursive: true });
  writeFileSync(join(vDirWin, 'manifest.json'), JSON.stringify({ id: activeVer, version: '1.0.0', files: [] }));
  writeFileSync(join(macUnRootWin, 'current.json'), JSON.stringify({ current: activeVer, previous: null }));

  const unRes = uninstallBridge({
    installRoot: macUnRoot,
    keepRegistration: true,
    platform: 'darwin',
    getRunningNodeCommandLinesFn: () => getRunningNodeCommandLines('darwin', {
      execFileSyncFn: (cmd, args) => {
        const fullLine = `/opt/homebrew/bin/node ${macUnRoot}/versions/${activeVer}/bridge/server.mjs`;
        return (args.includes('-ww') ? fullLine : fullLine.slice(0, 79)) + '\n';
      }
    }),
  });
  assert.equal(unRes.report.deferred.length, 1, 'in-use macOS version must be deferred');
  assert.equal(unRes.report.deferred[0].version, activeVer);
  assert.equal(unRes.report.deferred[0].reason, 'in_use_by_running_process');
  assert.equal(existsSync(vDirWin), true, 'in-use version directory must not be deleted');

  // 3. MINOR-2: Registration in installBridge does not require Registration.ps1 or Register-Clients.ps1 in packagingDir
  const emptyPkgDir = tempDir('empty-pkg-');
  const noPsHome = tempDir('nops-home-');
  mkdirSync(join(noPsHome, '.codex'), { recursive: true });
  const noPsDry = installBridge({
    sourceRoot: repo,
    installRoot: join(subBase, 'nops-root'),
    registerClients: true,
    clientsHomeDir: noPsHome,
    packagingDir: emptyPkgDir,
    dryRun: true,
  });
  assert.equal(noPsDry.exitCode, 0, 'registration succeeds even when packagingDir has no .ps1 files');
  assert.equal(noPsDry.report.registration.find(c => c.client === 'codex').status, 'registered');
});


