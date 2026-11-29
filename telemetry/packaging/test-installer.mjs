// node --test telemetry/packaging/test-installer.mjs — cross-platform unit & integration tests for installer.mjs.
// All temporary files are isolated under <repo>/.work/p2-bridge-macos/installer-tests; real client configs and
// %LOCALAPPDATA%\DesktopWidgets are never touched.
import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import {
  mkdirSync, mkdtempSync, writeFileSync, readFileSync, rmSync, existsSync,
  readdirSync, symlinkSync, statSync
} from 'node:fs';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import { syncBuiltinESMExports } from 'node:module';
import {
  defaultInstallRoot, defaultTelemetryDir, assertSafeInstallRoot, testVersionId,
  getSha256, getSha256Bytes, getManifestFiles, newManifestObject, computeVersionIdFromFiles,
  computeSourceVersionPlan, testManifest, testPrivateDirectory, assertPrivateInstallRoot,
  buildPosixLauncher, writeLaunchers, writeDiscovery, readCurrent,
  editJsonMcpServers, editTomlMcpServer, newConfigBackup, getClientAdapters,
  invokeClientAdapter, registerClients, installBridge, uninstallBridge, testBridgeHealth
} from './installer.mjs';

const here = fileURLToPath(new URL('.', import.meta.url));
const repo = resolve(here, '..', '..');
const workRoot = join(repo, '.work', 'p2-bridge-macos', 'installer-tests');
rmSync(workRoot, { recursive: true, force: true });
mkdirSync(workRoot, { recursive: true });
after(() => { try { rmSync(workRoot, { recursive: true, force: true }); } catch {} });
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

