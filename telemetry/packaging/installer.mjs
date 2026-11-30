// Cross-platform installer, client configurator and health checker for Widgets Bridge (Node >= 20, no external deps).
// Supports Windows (win32), macOS (darwin) and Linux (linux).
import {
  existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync, copyFileSync,
  renameSync, rmSync, statSync, lstatSync, chmodSync, chownSync, realpathSync, readlinkSync,
  constants as fsConstants
} from 'node:fs';
import {
  join, resolve, dirname, basename, isAbsolute, sep,
  win32 as winPath, posix as posixPath
} from 'node:path';
import { createHash, randomUUID } from 'node:crypto';
import { homedir } from 'node:os';
import { execFileSync, spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { querySddlSync, copyFileAclSync, setPrivateAclSync, closeSddlHelper } from '../bridge/sddl-helper.mjs';
import { getCurrentUserSid, standardDesktopWidgetsRoot } from '../bridge/reader.mjs';

export { standardDesktopWidgetsRoot };

const sleepSync = ms => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
const pathOf = (platform = process.platform) => (platform === 'win32' ? winPath : posixPath);
const isCaseInsensitive = (platform = process.platform) => platform === 'win32' || platform === 'darwin';

const wordCollator = new Intl.Collator('en-US', { sensitivity: 'variant', caseFirst: 'lower' });
export const wordSort = (a, b) => wordCollator.compare(a, b) || (a < b ? -1 : a > b ? 1 : 0);

export function defaultInstallRoot(env = process.env, platform = process.platform) {
  const root = standardDesktopWidgetsRoot(env, platform);
  return root ? pathOf(platform).join(root, 'bridge') : null;
}

export function defaultTelemetryDir(env = process.env, platform = process.platform) {
  const root = standardDesktopWidgetsRoot(env, platform);
  return root ? pathOf(platform).join(root, 'telemetry') : null;
}

export function defaultHomeDir(env = process.env, platform = process.platform) {
  if (platform === 'win32') return env.USERPROFILE || env.HOME || homedir();
  return env.HOME || env.USERPROFILE || homedir();
}

export function isRootedPath(p, platform = process.platform) {
  if (typeof p !== 'string' || p.length === 0 || p.includes('\0')) return false;
  if (platform === 'win32') return winPath.isAbsolute(p) && /^[A-Za-z]:[\\/]/.test(p) && !p.startsWith('\\\\') && !p.startsWith('//');
  return p.startsWith('/') && !p.startsWith('//');
}

function checkReparseRecursive(dir) {
  let entries;
  try { entries = readdirSync(dir, { withFileTypes: true }); } catch { return null; }
  for (const e of entries) {
    const full = join(dir, e.name);
    if (e.isSymbolicLink()) return full;
    let st;
    try { st = lstatSync(full); } catch { continue; }
    if (st.isSymbolicLink()) return full;
    if (st.isDirectory()) {
      const found = checkReparseRecursive(full);
      if (found) return found;
    }
  }
  return null;
}

export function assertSafeInstallRoot(root, platform = process.platform) {
  const pOps = pathOf(platform);
  if (!root || typeof root !== 'string' || !pOps.isAbsolute(root) || root.startsWith('\\\\') || root.startsWith('//')) {
    throw new Error(`InstallRoot must be absolute: ${root}`);
  }
  if (platform === 'win32' && !/^[A-Za-z]:[\\/]/.test(root)) {
    throw new Error(`InstallRoot must be absolute: ${root}`);
  }
  if (platform !== 'win32') {
    if (root.includes('//') || root.split('/').some(s => s === '.' || s === '..')) {
      throw new Error(`InstallRoot must be canonical and absolute: ${root}`);
    }
  }
  const full = platform === 'win32'
    ? winPath.resolve(root).replace(/\\+$/, '')
    : (root.length > 1 ? root.replace(/\/+$/, '') : '/');
  if (platform === 'win32') {
    const driveRoot = winPath.parse(full).root.replace(/\\+$/, '');
    if (full.toLowerCase() === driveRoot.toLowerCase()) {
      throw new Error(`InstallRoot must not be a drive root: ${root}`);
    }
  } else if (full === '/' || full.length < 2) {
    throw new Error(`InstallRoot must not be a drive root: ${root}`);
  }

  let p = full;
  while (p) {
    if (existsSync(p)) {
      const st = lstatSync(p);
      if (st.isSymbolicLink()) throw new Error(`InstallRoot contains a reparse point: ${p}`);
    }
    const parent = pOps.dirname(p);
    if (!parent || parent === p) break;
    p = parent;
  }
  if (existsSync(full)) {
    const rp = checkReparseRecursive(full);
    if (rp) throw new Error(`InstallRoot contains a reparse point: ${rp}`);
  }
  return full;
}

export function getSha256Bytes(bytes) {
  return createHash('sha256').update(bytes).digest('hex').toLowerCase();
}

export function getSha256(filePath) {
  return getSha256Bytes(readFileSync(filePath));
}

export function testVersionId(id) {
  return typeof id === 'string' && /^\d+\.\d+\.\d+-[0-9a-f]{12}$/.test(id);
}

export function assertVersionId(id, what) {
  if (!testVersionId(id)) throw new Error(`${what} is not a valid version id`);
}

function collectFilesRecursive(dir, base = dir) {
  const list = [];
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const full = join(dir, entry.name);
    if (entry.isDirectory()) {
      list.push(...collectFilesRecursive(full, base));
    } else if (entry.isFile()) {
      if (entry.name === 'manifest.json' && dir === base) continue;
      list.push(full.slice(base.length + 1).replaceAll('\\', '/'));
    }
  }
  return list;
}

export function getManifestFiles(dir) {
  const base = resolve(dir);
  return collectFilesRecursive(base, base).sort(wordSort);
}

export function newManifestObject(dir) {
  const base = resolve(dir);
  return getManifestFiles(base).map(rel => ({
    path: rel,
    sha256: getSha256(join(base, ...rel.split('/'))),
  }));
}

export const ID_FILE_FILTER = rel =>
  /^bridge\/[^/]+\.(mjs|cmd)$/.test(rel) ||
  /^bridge\/package(-lock)?\.json$/.test(rel) ||
  /^schema\/([^/]+\/)?[^/]+\.json$/.test(rel);

export function computeVersionIdFromFiles(files, packageVersion) {
  const idLines = files
    .filter(f => ID_FILE_FILTER(f.path))
    .map(f => `${f.path}\t${f.sha256}`);
  const hex = getSha256Bytes(Buffer.from(idLines.join('\n'), 'utf8')).slice(0, 12);
  return `${packageVersion}-${hex}`;
}

export function computeSourceVersionPlan(sourceTelemetryDir) {
  const base = resolve(sourceTelemetryDir);
  const files = [];
  for (const sub of ['bridge', 'schema', 'fixtures']) {
    const subDir = join(base, sub);
    if (!existsSync(subDir)) continue;
    for (const relPath of collectFilesRecursive(subDir, base)) {
      files.push({ path: relPath, sha256: getSha256(join(base, ...relPath.split('/'))) });
    }
  }
  files.sort((a, b) => wordSort(a.path, b.path));
  const idFiles = files.filter(f => ID_FILE_FILTER(f.path));
  const pkg = JSON.parse(readFileSync(join(base, 'bridge', 'package.json'), 'utf8'));
  return { id: computeVersionIdFromFiles(idFiles, pkg.version), version: pkg.version, idFiles, files };
}

export function testManifest(versionDir) {
  const mf = join(versionDir, 'manifest.json');
  if (!existsSync(mf)) return { ok: false, problems: ['manifest.json missing'] };
  let m;
  try { m = JSON.parse(readFileSync(mf, 'utf8')); }
  catch (err) { return { ok: false, problems: [`manifest.json unreadable: ${err.message}`] }; }
  const problems = [];
  const files = Array.isArray(m.files) ? m.files : [];
  const listed = new Set();
  for (const f of files) {
    listed.add(f.path);
    const p = join(versionDir, ...String(f.path).split('/'));
    if (!existsSync(p)) { problems.push(`missing: ${f.path}`); continue; }
    if (getSha256(p) !== f.sha256) problems.push(`hash mismatch: ${f.path}`);
  }
  for (const actual of getManifestFiles(versionDir)) {
    if (!listed.has(actual)) problems.push(`unlisted: ${actual}`);
  }
  if (!existsSync(join(versionDir, 'bridge', 'node_modules'))) {
    problems.push('bridge\\node_modules missing');
  }
  if (m.id !== basename(versionDir)) {
    problems.push('manifest id differs from directory name');
  }
  return { ok: problems.length === 0, problems };
}

// ---------- Directory security (Windows DACL / POSIX 0700) ----------
const SDDL_SID_MAP = {
  SY: 'S-1-5-18',
  BA: 'S-1-5-32-544',
  WD: 'S-1-1-0',
  BU: 'S-1-5-32-545',
  AU: 'S-1-5-11',
  AN: 'S-1-5-7',
  BG: 'S-1-5-32-546',
  IU: 'S-1-5-4',
  NU: 'S-1-5-2',
  LS: 'S-1-5-19',
  NS: 'S-1-5-20',
};

const SDDL_DOMAIN_RID_MAP = {
  LA: '500',
  LG: '501',
  DA: '512',
  DU: '513',
  DG: '514',
  CA: '517',
  SA: '518',
  EA: '519',
  PA: '520',
};

function expandSidAlias(token, userSid = null) {
  if (!token) return '';
  const upper = token.toUpperCase();
  if (SDDL_SID_MAP[upper]) return SDDL_SID_MAP[upper];
  const rid = SDDL_DOMAIN_RID_MAP[upper];
  if (rid && userSid) {
    const m = String(userSid).toUpperCase().match(/^(S-1-5-21(?:-\d+)+)-\d+$/);
    if (m) return `${m[1]}-${rid}`;
  }
  return upper;
}

function parseSddlSections(sddl) {
  const sections = {};
  let depth = 0, current = null, start = 0;
  for (let i = 0; i < sddl.length; i++) {
    const c = sddl[i];
    if (c === '(') depth++;
    else if (c === ')') depth = Math.max(0, depth - 1);
    else if (depth === 0 && sddl[i + 1] === ':' && (c === 'O' || c === 'G' || c === 'D' || c === 'S')) {
      if (current) sections[current] = sddl.slice(start, i);
      current = c; start = i + 2; i++;
    }
  }
  if (current) sections[current] = sddl.slice(start);
  return sections;
}

export function setPrivateDirectorySecurity(dir, { platform = process.platform } = {}) {
  if (platform === 'win32') {
    if (!setPrivateAclSync(dir, { isDir: true })) {
      const sid = getCurrentUserSid();
      if (!sid) throw new Error('Cannot resolve current Windows user SID for private directory ACL.');
      execFileSync('icacls.exe', [
        dir, '/inheritance:r', '/grant:r',
        `*${sid}:(OI)(CI)F`, '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F'
      ], { stdio: 'ignore', windowsHide: true });
    }
    return;
  }
  chmodSync(dir, 0o700);
}

export function testPrivateDirectory(dir, { platform = process.platform, getuid = process.getuid } = {}) {
  if (platform === 'win32') {
    const userSid = getCurrentUserSid();
    const trusted = new Set([userSid?.toUpperCase(), 'S-1-5-18', 'S-1-5-32-544'].filter(Boolean));
    const sddl = querySddlSync(dir);
    if (!sddl) return { ok: false, problems: ['security_query_failed'] };
    const sections = parseSddlSections(sddl);
    const problems = [];
    const owner = expandSidAlias(sections.O, userSid);
    if (!owner || !trusted.has(owner)) problems.push(`owner ${owner || 'missing'}`);
    const dacl = sections.D ?? '';
    if (!sections.D || /NO_ACCESS_CONTROL/i.test(dacl)) {
      problems.push('null_dacl');
    } else {
      const aceRegex = /\(([^)]+)\)/g;
      const seenAllow = new Set();
      let match;
      while ((match = aceRegex.exec(dacl)) !== null) {
        const parts = match[1].split(';');
        const type = parts[0]?.toUpperCase();
        const trustee = expandSidAlias(parts[5], userSid);
        if (type === 'A' || type === 'OA' || type === 'XA' || type === 'ZA') {
          if (!trusted.has(trustee) && !seenAllow.has(trustee)) {
            seenAllow.add(trustee);
            problems.push(`allow ${trustee}`);
          }
        }
      }
    }
    return { ok: problems.length === 0, problems };
  }

  let st;
  try { st = lstatSync(dir); }
  catch (err) { return { ok: false, problems: [`stat failed: ${err.message}`] }; }
  const problems = [];
  if (st.isSymbolicLink()) problems.push('symlink');
  if (!st.isDirectory()) problems.push('not_directory');
  const currentUid = typeof getuid === 'function' ? Number(getuid()) : null;
  if (Number.isInteger(currentUid) && Number(st.uid) !== currentUid) {
    problems.push(`owner ${st.uid}`);
  }
  const mode = Number(st.mode);
  if ((mode & 0o077) !== 0) {
    problems.push(`mode 0${(mode & 0o777).toString(8)}`);
  }
  return { ok: problems.length === 0, problems };
}

export function assertPrivateInstallRoot(root, { platform = process.platform, getuid = process.getuid } = {}) {
  const chk = testPrivateDirectory(root, { platform, getuid });
  if (!chk.ok) {
    const def = platform === 'win32'
      ? '%LOCALAPPDATA%\\DesktopWidgets\\bridge'
      : platform === 'darwin'
        ? '~/Library/Application Support/DesktopWidgets/bridge'
        : '~/.local/state/DesktopWidgets/bridge';
    throw new Error(`InstallRoot is accessible to other principals (${chk.problems.join(', ')}); use a private directory (default: ${def}).`);
  }
}

// ---------- Atomic writes, launchers & discovery.json ----------
export function resolveWriteTargetPath(filePath) {
  let current = filePath;
  for (let depth = 0; depth < 40; depth++) {
    let st;
    try { st = lstatSync(current); } catch { return current; }
    if (!st.isSymbolicLink()) return current;
    try { return realpathSync(current); } catch {
      const link = readlinkSync(current);
      current = isAbsolute(link) ? link : resolve(dirname(current), link);
    }
  }
  throw new Error(`Too many levels of symbolic links: ${filePath}`);
}

export function writeAtomicBytes(filePath, bytes, { mode = null, guard = null } = {}) {
  const targetPath = resolveWriteTargetPath(filePath);
  let existingStat = null;
  try {
    if (existsSync(targetPath)) existingStat = lstatSync(targetPath);
  } catch {}
  const effectiveMode = mode !== null
    ? mode
    : (existingStat && existingStat.mode !== undefined ? (Number(existingStat.mode) & 0o7777) : null);
  const tmp = `${targetPath}.tmp-wb-${randomUUID().replaceAll('-', '')}`;
  writeFileSync(tmp, bytes, effectiveMode !== null ? { mode: effectiveMode } : undefined);
  try {
    if (existingStat) {
      if (process.platform === 'win32') {
        if (!copyFileAclSync(targetPath, tmp)) {
          throw new Error(`Failed to preserve security descriptor for ${targetPath}`);
        }
      }
      if (existingStat.uid !== undefined && existingStat.gid !== undefined) {
        try { chownSync(tmp, Number(existingStat.uid), Number(existingStat.gid)); } catch {}
      }
    }
    if (effectiveMode !== null) {
      try { chmodSync(tmp, effectiveMode); } catch {}
    }
    if (existingStat || existsSync(targetPath)) {
      for (let a = 1; ; a++) {
        if (guard && !guard()) return false;
        try {
          renameSync(tmp, targetPath);
          break;
        } catch (err) {
          if (a >= 5 || (err.code !== 'EBUSY' && err.code !== 'EPERM' && err.code !== 'EACCES')) throw err;
          sleepSync(200);
        }
      }
    } else {
      if (guard && !guard()) return false;
      renameSync(tmp, targetPath);
    }
    if (effectiveMode !== null && process.platform !== 'win32') {
      try { chmodSync(targetPath, effectiveMode); } catch {}
    }
    return true;
  } finally {
    if (existsSync(tmp)) {
      try { rmSync(tmp, { force: true }); } catch {}
    }
  }
}

export function writeAtomicText(filePath, text, { mode = null } = {}) {
  writeAtomicBytes(filePath, Buffer.from(text, 'utf8'), { mode });
}

export function shSingleQuote(s) {
  return `'${String(s).replaceAll("'", "'\\''")}'`;
}

export function buildPosixLauncher(versionId, entryFile, pinnedNode = process.execPath) {
  return [
    '#!/bin/sh',
    'set -e',
    'SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)',
    `PINNED_NODE=${shSingleQuote(pinnedNode)}`,
    'NODE_BIN=""',
    'for candidate in "$PINNED_NODE" "/opt/homebrew/bin/node" "/usr/local/bin/node"; do',
    '  if [ -n "$candidate" ] && [ -x "$candidate" ]; then',
    '    NODE_BIN="$candidate"',
    '    break',
    '  fi',
    'done',
    'if [ -z "$NODE_BIN" ]; then',
    '  NODE_BIN=$(command -v node 2>/dev/null || true)',
    'fi',
    'if [ -z "$NODE_BIN" ] || [ ! -x "$NODE_BIN" ]; then',
    '  echo "node_not_found" >&2',
    '  exit 2',
    'fi',
    `exec "$NODE_BIN" "$SCRIPT_DIR/versions/${versionId}/bridge/${entryFile}" "$@"`,
    ''
  ].join('\n');
}

export function launcherNames(platform = process.platform) {
  if (platform === 'win32') {
    return {
      cli: 'widgets-bridge.cmd',
      server: 'widgets-bridge-server.cmd',
      legacyCli: 'bridge-cli.cmd',
      legacyServer: 'bridge-server.cmd',
    };
  }
  return {
    cli: 'widgets-bridge',
    server: 'widgets-bridge-server',
    legacyCli: null,
    legacyServer: null,
  };
}

export function writeLaunchers(root, versionId, { platform = process.platform, execPath = process.execPath } = {}) {
  const pOps = pathOf(platform);
  if (platform === 'win32') {
    const serverCmd = `@echo off\r\nnode "%~dp0versions\\${versionId}\\bridge\\server.mjs" %*\r\n`;
    const cliCmd = `@echo off\r\nnode "%~dp0versions\\${versionId}\\bridge\\cli.mjs" %*\r\n`;
    writeAtomicText(pOps.join(root, 'bridge-server.cmd'), serverCmd);
    writeAtomicText(pOps.join(root, 'bridge-cli.cmd'), cliCmd);
    writeAtomicText(pOps.join(root, 'widgets-bridge-server.cmd'), serverCmd);
    writeAtomicText(pOps.join(root, 'widgets-bridge.cmd'), cliCmd);
    return;
  }
  writeAtomicText(pOps.join(root, 'widgets-bridge-server'), buildPosixLauncher(versionId, 'server.mjs', execPath), { mode: 0o755 });
  writeAtomicText(pOps.join(root, 'widgets-bridge'), buildPosixLauncher(versionId, 'cli.mjs', execPath), { mode: 0o755 });
}

export function getBridgeContract(versionDir) {
  const schema = JSON.parse(readFileSync(join(versionDir, 'schema', 'bridge-output.schema.json'), 'utf8'));
  const core = readFileSync(join(versionDir, 'bridge', 'core.mjs'), 'utf8');
  const matches = [...new Set([...core.matchAll(/schema_extension:\s*'(api-limits\/[^']+)'/g)].map(m => m[1]))];
  const ext = matches.length === 1 ? matches[0] : null;
  return {
    schemaVersion: schema.properties.schemaVersion.const,
    policy_version: schema.properties.policy_version.const,
    api_limits_extension: ext,
  };
}

export function getBridgeCapabilities(versionDir, contract) {
  const optPath = join(versionDir, 'bridge', 'options.mjs');
  const readerPath = join(versionDir, 'bridge', 'reader.mjs');
  const diagPath = join(versionDir, 'bridge', 'diagnostics.mjs');
  const diagSchemaPath = join(versionDir, 'schema', 'read-diagnostics.schema.json');
  const optText = existsSync(optPath) ? readFileSync(optPath, 'utf8') : '';
  const readerText = existsSync(readerPath) ? readFileSync(readerPath, 'utf8') : '';
  const facts = /^[^/\r\n]*['"]facts['"]/m.test(optText);
  const api = Boolean(contract.api_limits_extension) && readerText.includes('api-balances-snapshot.json');
  const diag = existsSync(diagPath) && existsSync(diagSchemaPath) && /^[^/\r\n]*['"]diagnose['"]/m.test(optText);
  return { facts, api_limits: api, read_diagnostics: diag };
}

export function readCurrent(root) {
  const p = join(root, 'current.json');
  if (!existsSync(p)) return null;
  return JSON.parse(readFileSync(p, 'utf8'));
}

export function writeDiscovery(root, versionId, { platform = process.platform, env = process.env } = {}) {
  assertVersionId(versionId, 'discovery version');
  const pOps = pathOf(platform);
  const vdir = join(root, 'versions', versionId);
  const manifest = JSON.parse(readFileSync(join(vdir, 'manifest.json'), 'utf8'));
  const cur = readCurrent(root);
  const names = launcherNames(platform);
  const cli = pOps.join(root, names.cli);
  const srv = pOps.join(root, names.server);
  const telDir = defaultTelemetryDir(env, platform);
  const snap = file => (telDir ? pOps.join(telDir, file) : null);
  const contract = getBridgeContract(vdir);
  const cap = getBridgeCapabilities(vdir, contract);
  const commands = {};
  if (cap.facts) commands.facts = `"${cli}" facts --json`;
  if (cap.read_diagnostics) commands.diagnose = `"${cli}" diagnose --json`;
  commands.cli = `"${cli}"`;
  const tools = ['get_telemetry_and_quotas'];
  if (cap.read_diagnostics) tools.push('get_read_diagnostics');
  commands.mcp = {
    server_name: 'widgets-bridge',
    transport: 'stdio',
    command: srv,
    args: [],
    tools,
  };
  const data = [
    { key: 'subscription_quotas', snapshot: snap('quotas-snapshot.json'), optional: false },
    { key: 'hardware_state', snapshot: snap('hardware-snapshot.json'), optional: false },
  ];
  if (cap.api_limits) {
    data.push({ key: 'api_limits', snapshot: snap('api-balances-snapshot.json'), optional: true });
  }
  const doc = {
    schemaVersion: '1.0.0',
    kind: 'widgets-bridge-discovery',
    name: 'widgets-bridge',
    written_at: new Date().toISOString(),
    bridge: {
      version_id: versionId,
      package_version: manifest.version,
      installed_at: cur?.installed_at ?? null,
      install_root: root,
    },
    telemetry_contract: contract,
    capabilities: cap,
    launchers: { cli, mcp_server: srv },
    commands,
    telemetry_dir: telDir,
    telemetry_dir_env_override: 'DESKTOP_WIDGETS_TELEMETRY_DIR',
    data,
    note: 'Freshness and statuses are not stored here: only "facts" (or the MCP tool) returns them, checked against the contract. Paths are private to this machine.',
  };
  writeAtomicText(join(root, 'discovery.json'), JSON.stringify(doc, null, 2));
}

// ---------- Strict byte-preserving JSON & TOML configuration editors ----------
const utf8DecoderFatal = new TextDecoder('utf-8', { fatal: true });

export function splitBom(bytes) {
  if (bytes.length >= 3 && bytes[0] === 0xEF && bytes[1] === 0xBB && bytes[2] === 0xBF) {
    return { bom: true, bytes: Buffer.from(bytes.subarray(3)) };
  }
  return { bom: false, bytes: Buffer.from(bytes) };
}

export function joinBom(bom, bytes) {
  if (!bom) return Buffer.from(bytes);
  return Buffer.concat([Buffer.from([0xEF, 0xBB, 0xBF]), bytes]);
}

export function getNewLine(text) {
  return text.includes('\r\n') ? '\r\n' : '\n';
}

// Byte-indexed strict JSON scanner (disallows comments, trailing commas, duplicate keys in root and child `key`).
export function scanJson(bytes, key = 'mcpServers') {
  utf8DecoderFatal.decode(bytes);
  const n = bytes.length;
  let i = 0;
  const ws = () => {
    while (i < n && (bytes[i] === 0x20 || bytes[i] === 0x09 || bytes[i] === 0x0A || bytes[i] === 0x0D)) i++;
  };
  const isHex = b => (b >= 0x30 && b <= 0x39) || (b >= 0x41 && b <= 0x46) || (b >= 0x61 && b <= 0x66);
  const readString = () => {
    if (i >= n || bytes[i] !== 0x22) throw new Error('expected string');
    const start = i++;
    while (i < n) {
      const b = bytes[i];
      if (b === 0x22) {
        i++;
        const raw = bytes.subarray(start, i).toString('utf8');
        return { value: JSON.parse(raw), start, end: i };
      }
      if (b < 0x20) throw new Error('control character in string');
      if (b === 0x5C) {
        i++;
        if (i >= n) throw new Error('unterminated escape');
        const e = bytes[i++];
        if (e === 0x75) {
          if (i + 4 > n || !isHex(bytes[i]) || !isHex(bytes[i + 1]) || !isHex(bytes[i + 2]) || !isHex(bytes[i + 3])) {
            throw new Error('invalid unicode escape');
          }
          i += 4;
        } else if (![0x22, 0x5C, 0x2F, 0x62, 0x66, 0x6E, 0x72, 0x74].includes(e)) {
          throw new Error('invalid escape');
        }
      } else {
        i++;
      }
    }
    throw new Error('unterminated string');
  };

  const readNumber = () => {
    const start = i;
    if (bytes[i] === 0x2D) i++;
    if (i >= n) throw new Error('invalid number');
    if (bytes[i] === 0x30) {
      i++;
      if (i < n && bytes[i] >= 0x30 && bytes[i] <= 0x39) throw new Error('leading zero');
    } else if (bytes[i] >= 0x31 && bytes[i] <= 0x39) {
      while (i < n && bytes[i] >= 0x30 && bytes[i] <= 0x39) i++;
    } else throw new Error('invalid number');
    if (i < n && bytes[i] === 0x2E) {
      i++;
      if (i >= n || bytes[i] < 0x30 || bytes[i] > 0x39) throw new Error('invalid fraction');
      while (i < n && bytes[i] >= 0x30 && bytes[i] <= 0x39) i++;
    }
    if (i < n && (bytes[i] === 0x65 || bytes[i] === 0x45)) {
      i++;
      if (i < n && (bytes[i] === 0x2B || bytes[i] === 0x2D)) i++;
      if (i >= n || bytes[i] < 0x30 || bytes[i] > 0x39) throw new Error('invalid exponent');
      while (i < n && bytes[i] >= 0x30 && bytes[i] <= 0x39) i++;
    }
    if (i === start) throw new Error('invalid number');
  };

  const readLiteral = word => {
    for (let k = 0; k < word.length; k++) {
      if (i >= n || bytes[i] !== word.charCodeAt(k)) throw new Error(`expected ${word}`);
      i++;
    }
  };

  const readArray = depth => {
    if (depth > 256) throw new Error('max depth exceeded');
    i++; // '['
    ws();
    if (i < n && bytes[i] === 0x5D) { i++; return; }
    while (true) {
      readValue(depth + 1);
      ws();
      if (i < n && bytes[i] === 0x2C) {
        i++;
        ws();
        if (i < n && bytes[i] === 0x5D) throw new Error('trailing comma in array');
        continue;
      }
      if (i < n && bytes[i] === 0x5D) { i++; return; }
      throw new Error('unterminated array');
    }
  };

  const readObject = (depth, targetKey) => {
    if (depth > 256) throw new Error('max depth exceeded');
    const open = i++;
    const members = [];
    const seen = new Set();
    let child = null;
    ws();
    if (i < n && bytes[i] === 0x7D) {
      const close = i++;
      return { open, close, members, child };
    }
    while (true) {
      ws();
      if (i >= n || bytes[i] !== 0x22) throw new Error('expected property name');
      const k = readString();
      if (seen.has(k.value)) throw new Error('duplicate key in the scanned object');
      seen.add(k.value);
      const start = k.start;
      ws();
      if (i >= n || bytes[i] !== 0x3A) throw new Error('expected colon');
      i++;
      ws();
      const valueStart = i;
      const isTarget = targetKey !== null && k.value === targetKey;
      if (isTarget) {
        if (i >= n || bytes[i] !== 0x7B) throw new Error(`${targetKey} is not an object`);
        child = readObject(depth + 1, null);
      } else {
        readValue(depth + 1);
      }
      const end = i;
      members.push({ name: k.value, start, valueStart, end });
      ws();
      if (i < n && bytes[i] === 0x2C) {
        i++;
        ws();
        if (i < n && bytes[i] === 0x7D) throw new Error('trailing comma in object');
        continue;
      }
      if (i < n && bytes[i] === 0x7D) {
        const close = i++;
        return { open, close, members, child };
      }
      throw new Error('unexpected end of object');
    }
  };

  function readValue(depth) {
    ws();
    if (i >= n) throw new Error('unexpected end of document');
    const b = bytes[i];
    if (b === 0x7B) readObject(depth, null);
    else if (b === 0x5B) readArray(depth);
    else if (b === 0x22) readString();
    else if (b === 0x74) readLiteral('true');
    else if (b === 0x66) readLiteral('false');
    else if (b === 0x6E) readLiteral('null');
    else if (b === 0x2D || (b >= 0x30 && b <= 0x39)) readNumber();
    else throw new Error('invalid json value');
  }

  ws();
  if (i >= n || bytes[i] !== 0x7B) throw new Error('root is not an object');
  const root = readObject(0, key);
  ws();
  if (i !== n) throw new Error('trailing content after the root object');
  return root;
}

function convertToJsonLiteral(s) {
  let out = '"';
  for (let i = 0; i < s.length; i++) {
    const ch = s[i];
    const code = s.charCodeAt(i);
    if (ch === '"') out += '\\"';
    else if (ch === '\\') out += '\\\\';
    else if (code < 0x20) out += `\\u${code.toString(16).padStart(4, '0')}`;
    else out += ch;
  }
  return out + '"';
}

function convertToJsonText(value, indent, step, nl, compact) {
  if (value === null || value === undefined) return 'null';
  if (typeof value === 'boolean') return value ? 'true' : 'false';
  if (typeof value === 'string') return convertToJsonLiteral(value);
  if (typeof value === 'number') return String(value);
  if (Array.isArray(value)) {
    if (value.length === 0) return '[]';
    return '[' + value.map(x => convertToJsonText(x, indent, step, nl, true)).join(', ') + ']';
  }
  if (typeof value === 'object') {
    const keys = Object.keys(value);
    if (keys.length === 0) return '{}';
    const inner = indent + step;
    const items = keys.map(k => `${convertToJsonLiteral(k)}: ${convertToJsonText(value[k], inner, step, nl, compact)}`);
    if (compact) return '{' + items.join(', ') + '}';
    return '{' + nl + inner + items.join(',' + nl + inner) + nl + indent + '}';
  }
  throw new Error(`Unsupported JSON value: ${typeof value}`);
}

function editBytes(bytes, start, end, insertText) {
  const ins = Buffer.from(insertText, 'utf8');
  return Buffer.concat([bytes.subarray(0, start), ins, bytes.subarray(end)]);
}

function getLineIndent(bytes, pos) {
  let s = pos;
  while (s > 0 && bytes[s - 1] !== 10) s--;
  let e = s;
  while (e < bytes.length && (bytes[e] === 32 || bytes[e] === 9)) e++;
  return bytes.subarray(s, e).toString('ascii');
}

function byteRangeHasNewline(bytes, from, to) {
  for (let i = from; i < to; i++) {
    if (bytes[i] === 10) return true;
  }
  return false;
}

function addJsonMember(bytes, obj, name, value, nl) {
  const lit = convertToJsonLiteral(name);
  if (obj.members.length === 0) {
    const closeIndent = getLineIndent(bytes, obj.open);
    const step = closeIndent.includes('\t') ? '\t' : '  ';
    const memberIndent = closeIndent + step;
    const text = `${lit}: ${convertToJsonText(value, memberIndent, step, nl, false)}`;
    return editBytes(bytes, obj.open + 1, obj.close, nl + memberIndent + text + nl + closeIndent);
  }
  const first = obj.members[0];
  const last = obj.members[obj.members.length - 1];
  if (byteRangeHasNewline(bytes, obj.open + 1, first.start)) {
    const memberIndent = getLineIndent(bytes, first.start);
    const step = memberIndent.includes('\t') ? '\t' : '  ';
    const text = `${lit}: ${convertToJsonText(value, memberIndent, step, nl, false)}`;
    return editBytes(bytes, last.end, last.end, ',' + nl + memberIndent + text);
  }
  const text = `${lit}: ${convertToJsonText(value, '', '', nl, true)}`;
  return editBytes(bytes, last.end, last.end, ', ' + text);
}

function getJsonMemberText(bytes, m) {
  return bytes.subarray(m.valueStart, m.end).toString('utf8');
}

function commandEquals(a, b, platform = process.platform) {
  if (typeof a !== 'string' || typeof b !== 'string') return false;
  return isCaseInsensitive(platform) ? a.toLowerCase() === b.toLowerCase() : a === b;
}

function testJsonEntryMatches(valueText, desired, platform = process.platform) {
  let obj;
  try { obj = JSON.parse(valueText); } catch { return false; }
  if (!obj || typeof obj !== 'object' || Array.isArray(obj)) return false;
  for (const [k, want] of Object.entries(desired)) {
    if (!Object.prototype.hasOwnProperty.call(obj, k)) return false;
    const got = obj[k];
    if (typeof want === 'string') {
      if (typeof got !== 'string') return false;
      if (k === 'command') { if (!commandEquals(got, want, platform)) return false; }
      else if (got !== want) return false;
    } else if (typeof want === 'number') {
      if (typeof got !== 'number' || got !== want) return false;
    } else if (Array.isArray(want)) {
      if (!Array.isArray(got) || got.length !== want.length) return false;
      for (let i = 0; i < want.length; i++) {
        if (typeof got[i] !== 'string' || got[i] !== String(want[i])) return false;
      }
    } else return false;
  }
  return true;
}

function getJsonEntryCommand(valueText) {
  try {
    const obj = JSON.parse(valueText);
    return obj && typeof obj === 'object' && !Array.isArray(obj) && typeof obj.command === 'string' ? obj.command : null;
  } catch {
    return null;
  }
}

export function editJsonMcpServers({ bytes, name, desired, launcher, remove = false, anyInstall = false, key = 'mcpServers', platform = process.platform }) {
  const split = splitBom(bytes);
  let b = split.bytes;
  let text = utf8DecoderFatal.decode(b);
  const fresh = text.trim().length === 0;
  if (fresh) {
    b = Buffer.from('{}', 'utf8');
    text = '{}';
  }
  const nl = getNewLine(text);
  const scan = scanJson(b, key);
  const servers = scan.child;
  let member = null, memberIdx = -1;
  if (servers) {
    for (let i = 0; i < servers.members.length; i++) {
      if (servers.members[i].name === name) {
        member = servers.members[i];
        memberIdx = i;
      }
    }
  }
  if (remove) {
    if (!member) return { status: 'not_registered', bytes: Buffer.from(bytes), changed: false };
    if (!anyInstall) {
      const cmd = getJsonEntryCommand(getJsonMemberText(b, member));
      if (cmd === null || !commandEquals(cmd, launcher, platform)) {
        return { status: 'kept_other_install', bytes: Buffer.from(bytes), changed: false };
      }
    }
    const count = servers.members.length;
    let nb;
    if (count === 1) nb = editBytes(b, servers.open + 1, servers.close, '');
    else if (memberIdx < count - 1) nb = editBytes(b, member.start, servers.members[memberIdx + 1].start, '');
    else nb = editBytes(b, servers.members[memberIdx - 1].end, member.end, '');
    return { status: 'removed', bytes: joinBom(split.bom, nb), changed: true };
  }
  if (member) {
    if (testJsonEntryMatches(getJsonMemberText(b, member), desired, platform)) {
      return { status: 'already', bytes: Buffer.from(bytes), changed: false };
    }
    const indent = getLineIndent(b, member.start);
    const step = indent.includes('\t') ? '\t' : '  ';
    const nb = editBytes(b, member.valueStart, member.end, convertToJsonText(desired, indent, step, nl, false));
    return { status: 'updated', bytes: joinBom(split.bom, nb), changed: true };
  }
  let nb = servers ? addJsonMember(b, servers, name, desired, nl) : addJsonMember(b, scan, key, { [name]: desired }, nl);
  if (fresh) nb = editBytes(nb, nb.length, nb.length, nl);
  return { status: 'registered', bytes: joinBom(split.bom, nb), changed: true };
}

// ---------- Structural TOML scanner & editor ----------
function tomlBad(m) {
  return new Error(`toml: ${m}`);
}

export function scanToml(t) {
  const tables = [];
  const keys = [];
  const n = t.length;
  let i = 0;
  let cur = [];
  let curTable = -1;

  const eol = pos => {
    if (t[pos] === '\r') { pos++; if (pos < n && t[pos] === '\n') pos++; return pos; }
    return pos + 1;
  };
  const toEol = pos => { while (pos < n && t[pos] !== '\r' && t[pos] !== '\n') pos++; return pos; };
  const ws = () => { while (i < n && (t[i] === ' ' || t[i] === '\t')) i++; };
  const wsNlComments = () => {
    while (i < n) {
      const c = t[i];
      if (c === ' ' || c === '\t' || c === '\r' || c === '\n') i++;
      else if (c === '#') i = toEol(i);
      else break;
    }
  };
  const bareChar = c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c === '_' || c === '-';

  const readHex = len => {
    if (i + len > n) throw tomlBad('bad unicode escape');
    const sub = t.slice(i, i + len);
    if (!/^[0-9a-fA-F]+$/.test(sub)) throw tomlBad('bad unicode escape');
    const cp = parseInt(sub, 16);
    i += len;
    try { return String.fromCodePoint(cp); } catch { throw tomlBad('bad unicode escape'); }
  };

  const readEscape = () => {
    const e = t[i++];
    switch (e) {
      case 'b': return '\b';
      case 't': return '\t';
      case 'n': return '\n';
      case 'f': return '\f';
      case 'r': return '\r';
      case '"': return '"';
      case '\\': return '\\';
      case 'u': return readHex(4);
      case 'U': return readHex(8);
      default: throw tomlBad('bad escape');
    }
  };

  const readBasic = () => {
    i++; // '"'
    let out = '';
    while (true) {
      if (i >= n) throw tomlBad('unterminated string');
      const c = t[i];
      if (c === '\r' || c === '\n') throw tomlBad('newline in single-line string');
      if (c === '"') { i++; return out; }
      if (c === '\\') { i++; if (i >= n) throw tomlBad('bad escape'); out += readEscape(); continue; }
      out += c; i++;
    }
  };

  const readLiteral = () => {
    i++; // "'"
    const s = i;
    while (i < n && t[i] !== '\'' && t[i] !== '\r' && t[i] !== '\n') i++;
    if (i >= n || t[i] !== '\'') throw tomlBad('unterminated literal string');
    const r = t.slice(s, i);
    i++;
    return r;
  };

  const skipMultiBasic = () => {
    i += 3;
    while (true) {
      if (i >= n) throw tomlBad('unterminated multi-line string');
      if (t[i] === '\\') { i += 2; continue; }
      if (t.startsWith('"""', i)) {
        i += 3;
        let extra = 0;
        while (extra < 2 && i < n && t[i] === '"') { i++; extra++; }
        return;
      }
      i++;
    }
  };

  const skipMultiLiteral = () => {
    i += 3;
    while (true) {
      if (i >= n) throw tomlBad('unterminated multi-line literal string');
      if (t.startsWith("'''", i)) {
        i += 3;
        let extra = 0;
        while (extra < 2 && i < n && t[i] === '\'') { i++; extra++; }
        return;
      }
      i++;
    }
  };

  const readKeyPath = () => {
    const parts = [];
    while (true) {
      ws();
      if (i >= n) throw tomlBad('unexpected end in key');
      const c = t[i];
      if (c === '"') parts.push(readBasic());
      else if (c === '\'') parts.push(readLiteral());
      else {
        const s = i;
        while (i < n && bareChar(t[i])) i++;
        if (i === s) throw tomlBad('empty or invalid key');
        parts.push(t.slice(s, i));
      }
      ws();
      if (i < n && t[i] === '.') { i++; continue; }
      return parts;
    }
  };

  const isDigit = ch => ch >= '0' && ch <= '9';
  const readValue = () => {
    if (i >= n) throw tomlBad('missing value');
    const c = t[i];
    let stringValue = null;
    if (c === '"') {
      if (t.startsWith('"""', i)) skipMultiBasic();
      else stringValue = readBasic();
    } else if (c === '\'') {
      if (t.startsWith("'''", i)) skipMultiLiteral();
      else stringValue = readLiteral();
    } else if (c === '[') {
      i++;
      while (true) {
        wsNlComments();
        if (i >= n) throw tomlBad('unterminated array');
        if (t[i] === ']') { i++; break; }
        readValue();
        wsNlComments();
        if (i < n && t[i] === ',') { i++; continue; }
        if (i < n && t[i] === ']') { i++; break; }
        throw tomlBad('bad array');
      }
    } else if (c === '{') {
      i++;
      while (true) {
        wsNlComments();
        if (i < n && t[i] === '}') { i++; break; }
        readKeyPath(); ws();
        if (i >= n || t[i] !== '=') throw tomlBad('bad inline table');
        i++; ws();
        readValue();
        wsNlComments();
        if (i < n && t[i] === ',') { i++; continue; }
        if (i < n && t[i] === '}') { i++; break; }
        throw tomlBad('bad inline table');
      }
    } else {
      const s = i;
      while (i < n && !' \t\r\n,]}#'.includes(t[i])) i++;
      if (i === s) throw tomlBad('missing value');
      if (i - s === 10 && i + 3 < n && t[i] === ' ' && isDigit(t[i + 1]) && isDigit(t[i + 2]) && t[i + 3] === ':'
        && isDigit(t[s]) && isDigit(t[s + 1]) && isDigit(t[s + 2]) && isDigit(t[s + 3]) && t[s + 4] === '-' && t[s + 7] === '-') {
        i++;
        while (i < n && !' \t\r\n,]}#'.includes(t[i])) i++;
      }
    }
    return { end: i, stringValue };
  };

  while (i < n) {
    const ls = i;
    ws();
    if (i >= n) break;
    const c = t[i];
    if (c === '\r' || c === '\n') { i = eol(i); continue; }
    if (c === '#') { i = toEol(i); if (i < n) i = eol(i); continue; }
    if (c === '[') {
      const arr = i + 1 < n && t[i + 1] === '[';
      i += arr ? 2 : 1;
      const parts = readKeyPath();
      ws();
      if (i >= n || t[i] !== ']') throw tomlBad('bad table header');
      i++;
      if (arr) {
        if (i >= n || t[i] !== ']') throw tomlBad('bad array-of-tables header');
        i++;
      }
      i = toEol(i); if (i < n) i = eol(i);
      tables.push({ path: parts, isArray: arr, start: ls, contentEnd: i, end: i });
      cur = parts;
      curTable = tables.length - 1;
      continue;
    }
    const kp = readKeyPath();
    ws();
    if (i >= n || t[i] !== '=') throw tomlBad("expected '=' after key");
    i++; ws();
    const vs = i;
    const { end: ve, stringValue } = readValue();
    keys.push({ fullPath: [...cur, ...kp], table: curTable, value: t.slice(vs, ve), stringValue });
    i = toEol(i); if (i < n) i = eol(i);
    if (curTable >= 0) tables[curTable].contentEnd = i;
  }

  for (let k = 0; k < tables.length; k++) {
    let end = k + 1 < tables.length ? tables[k + 1].start : n;
    let p = tables[k].contentEnd;
    while (p < end) {
      let q = p;
      while (q < end && (t[q] === ' ' || t[q] === '\t')) q++;
      if (q < end && t[q] === '#') { end = p; break; }
      p = toEol(p); if (p < n) p = eol(p);
    }
    tables[k].end = end;
  }
  return { tables, keys };
}

export function decodeTomlString(value) {
  const v = value.trim();
  if (v.length >= 2 && ((v[0] === '"' && !v.startsWith('"""')) || (v[0] === '\'' && !v.startsWith("'''")))) {
    try {
      const doc = scanToml(`k = ${v}\n`);
      if (doc.keys.length === 1 && doc.keys[0].value === v) return doc.keys[0].stringValue;
    } catch { return null; }
  }
  return null;
}

function testPathPrefix(path, prefix) {
  if (path.length < prefix.length) return false;
  for (let i = 0; i < prefix.length; i++) {
    if (path[i] !== prefix[i]) return false;
  }
  return true;
}

export function convertToTomlString(s) {
  if (!s.includes('\'') && !s.includes('\r') && !s.includes('\n')) return `'${s}'`;
  return '"' + s.replaceAll('\\', '\\\\').replaceAll('"', '\\"').replaceAll('\r', '\\r').replaceAll('\n', '\\n') + '"';
}

export function newTomlBlock(name, desired, nl) {
  const lines = [`[mcp_servers.${name}]`];
  for (const [k, v] of Object.entries(desired)) {
    if (typeof v === 'string') lines.push(`${k} = ${convertToTomlString(v)}`);
    else if (typeof v === 'number') lines.push(`${k} = ${v}`);
    else if (Array.isArray(v)) lines.push(`${k} = [${v.map(x => convertToTomlString(String(x))).join(', ')}]`);
    else throw new Error(`Unsupported TOML value for ${k}`);
  }
  return lines.join(nl) + nl;
}

export function getTomlState(text, name) {
  const doc = scanToml(text);
  const prefix = ['mcp_servers', name];
  const main = [];
  const subs = [];
  for (let i = 0; i < doc.tables.length; i++) {
    const tbl = doc.tables[i];
    if (!testPathPrefix(tbl.path, prefix)) continue;
    if (tbl.isArray) throw new Error(`ambiguous: array of tables [[mcp_servers.${name}]]`);
    if (tbl.path.length === 2) main.push(i);
    else subs.push(i);
  }
  if (main.length > 1) throw new Error(`ambiguous: table [mcp_servers.${name}] occurs ${main.length} times`);
  if (subs.length > 0 && main.length === 0) throw new Error(`ambiguous: sub-table of mcp_servers.${name} without its own table`);
  for (const k of doc.keys) {
    if (main.includes(k.table) || subs.includes(k.table)) continue;
    if (testPathPrefix(k.fullPath, prefix)) throw new Error(`ambiguous: mcp_servers.${name} is also defined by a key outside its table`);
    if (k.fullPath.length === 1 && k.fullPath[0] === 'mcp_servers') throw new Error('ambiguous: mcp_servers is defined as an inline value');
  }
  const state = {
    doc,
    main: null,
    subs: subs.map(idx => doc.tables[idx]),
    command: null,
    argsEmpty: false,
  };
  if (main.length === 1) {
    state.main = doc.tables[main[0]];
    const cmdKeys = doc.keys.filter(k => k.table === main[0] && k.fullPath.length === 3 && k.fullPath[2] === 'command');
    const argKeys = doc.keys.filter(k => k.table === main[0] && k.fullPath.length === 3 && k.fullPath[2] === 'args');
    if (cmdKeys.length > 1 || argKeys.length > 1) throw new Error(`ambiguous: repeated command/args keys in [mcp_servers.${name}]`);
    if (cmdKeys.length === 1) state.command = decodeTomlString(cmdKeys[0].value);
    if (argKeys.length === 1) state.argsEmpty = argKeys[0].value.replace(/\s+/g, '') === '[]';
  }
  return state;
}

export function editTomlMcpServer({ bytes, name, desired, launcher, remove = false, anyInstall = false, platform = process.platform }) {
  const split = splitBom(bytes);
  const text = utf8DecoderFatal.decode(split.bytes);
  const state = getTomlState(text, name);
  const nl = getNewLine(text);
  const main = state.main;
  if (remove) {
    if (!main) return { status: 'not_registered', bytes: Buffer.from(bytes), changed: false };
    if (!anyInstall && (state.command === null || !commandEquals(state.command, launcher, platform))) {
      return { status: 'kept_other_install', bytes: Buffer.from(bytes), changed: false };
    }
    const spans = [main, ...state.subs].sort((a, b) => b.start - a.start);
    let out = text;
    for (const s of spans) {
      out = out.slice(0, s.start) + out.slice(s.end);
    }
    const first = spans[spans.length - 1].start;
    if (first === out.length && out.endsWith(nl + nl)) {
      out = out.slice(0, out.length - nl.length);
      if (!text.endsWith('\n') && !text.endsWith('\r') && out.endsWith(nl)) {
        out = out.slice(0, out.length - nl.length);
      }
    }
    return { status: 'removed', bytes: joinBom(split.bom, Buffer.from(out, 'utf8')), changed: true };
  }
  let block = newTomlBlock(name, desired, nl);
  if (main) {
    const cmdWant = String(desired.command);
    if (state.command !== null && commandEquals(state.command, cmdWant, platform) && state.argsEmpty) {
      return { status: 'already', bytes: Buffer.from(bytes), changed: false };
    }
    const repl = main.end < text.length ? block + nl : block;
    const out = text.slice(0, main.start) + repl + text.slice(main.end);
    return { status: 'updated', bytes: joinBom(split.bom, Buffer.from(out, 'utf8')), changed: true };
  }
  let out = text;
  if (out.length > 0) {
    if (!out.endsWith('\n') && !out.endsWith('\r')) {
      out += nl + nl;
      block = block.slice(0, block.length - nl.length);
    } else {
      out += nl;
    }
  }
  out += block;
  return { status: 'registered', bytes: joinBom(split.bom, Buffer.from(out, 'utf8')), changed: true };
}

export function newConfigBackup(filePath, { platform = process.platform, copyFileAclSyncFn = copyFileAclSync } = {}) {
  const targetPath = resolveWriteTargetPath(filePath);
  let existingStat = null;
  try { existingStat = lstatSync(targetPath); } catch {}
  const now = new Date();
  const stamp = `${now.getFullYear()}${String(now.getMonth() + 1).padStart(2, '0')}${String(now.getDate()).padStart(2, '0')}`;
  for (let n = 1; n <= 1000; n++) {
    const dest = n === 1 ? `${filePath}.bak-widgets-bridge-${stamp}` : `${filePath}.bak-widgets-bridge-${stamp}-${n}`;
    try {
      copyFileSync(targetPath, dest, fsConstants.COPYFILE_EXCL);
    } catch (err) {
      if (err.code === 'EEXIST' || existsSync(dest)) continue;
      throw err;
    }
    try {
      if (platform === 'win32') {
        if (!copyFileAclSyncFn(targetPath, dest)) {
          throw new Error(`Failed to preserve security descriptor on backup file: ${dest}`);
        }
      }
      if (existingStat) {
        if (existingStat.uid !== undefined && existingStat.gid !== undefined) {
          try { chownSync(dest, Number(existingStat.uid), Number(existingStat.gid)); } catch {}
        }
        if (existingStat.mode !== undefined) {
          try { chmodSync(dest, Number(existingStat.mode) & 0o7777); } catch {}
        }
      }
      return dest;
    } catch (err) {
      try { rmSync(dest, { force: true }); } catch {}
      throw err;
    }
  }
  throw new Error('Cannot choose a free backup file name.');
}

// ---------- Client adapters & registration runner ----------
// Antigravity uses ~/.gemini/config/mcp_config.json (confirmed by built-in agy-customizations docs/mcp_servers.md
// and `agy mcp list`; ~/.gemini/antigravity is not used or documented).
export function getClientAdapters(homeDir, envMap, serverName, launcher, platform = process.platform) {
  const pOps = pathOf(platform);
  const envVal = k => (envMap && envMap[k] ? String(envMap[k]) : null);
  const claudeDir = envVal('CLAUDE_CONFIG_DIR');
  const codexHome = envVal('CODEX_HOME');
  const kimiHome = envVal('KIMI_CODE_HOME');
  const stdioJson = { type: 'stdio', command: launcher, args: [] };
  const codexDir = codexHome || pOps.join(homeDir, '.codex');
  const kimiDir = kimiHome || pOps.join(homeDir, '.kimi-code');
  const agyDir = pOps.join(homeDir, '.gemini', 'config');
  return [
    {
      id: 'claude-code',
      format: 'json',
      path: pOps.join(claudeDir || homeDir, '.claude.json'),
      presenceDir: null,
      requireFile: true,
      entry: stdioJson,
    },
    {
      id: 'codex',
      format: 'toml',
      path: pOps.join(codexDir, 'config.toml'),
      presenceDir: codexDir,
      requireFile: false,
      entry: { command: launcher, args: [], startup_timeout_sec: 20, tool_timeout_sec: 30 },
    },
    {
      id: 'kimi-code',
      format: 'json',
      path: pOps.join(kimiDir, 'mcp.json'),
      presenceDir: kimiDir,
      requireFile: false,
      entry: { command: launcher, args: [], startupTimeoutMs: 20000, toolTimeoutMs: 30000 },
    },
    {
      id: 'antigravity',
      format: 'json',
      path: pOps.join(agyDir, 'mcp_config.json'),
      presenceDir: agyDir,
      requireFile: false,
      entry: { command: launcher, args: [] },
    },
    {
      id: 'gemini-cli',
      unsupported: true,
      format: null,
      path: pOps.join(homeDir, '.gemini', 'settings.json'),
      reason: 'Gemini CLI is not installed here and no client-specific file was confirmed: ~/.gemini/settings.json is shared with other tools. Antigravity is covered by the antigravity adapter.',
    },
  ];
}

export function getEntryState(adapter, bytes, name, platform = process.platform) {
  if (adapter.format === 'json') {
    const split = splitBom(bytes);
    const scan = scanJson(split.bytes, 'mcpServers');
    let m = null;
    if (scan.child) {
      for (const x of scan.child.members) {
        if (x.name === name) m = x;
      }
    }
    if (!m) return { present: false, matches: false };
    return { present: true, matches: testJsonEntryMatches(getJsonMemberText(split.bytes, m), adapter.entry, platform) };
  }
  const split = splitBom(bytes);
  const st = getTomlState(utf8DecoderFatal.decode(split.bytes), name);
  const want = String(adapter.entry.command);
  return {
    present: Boolean(st.main),
    matches: Boolean(st.main && st.command !== null && commandEquals(st.command, want, platform) && st.argsEmpty),
  };
}

function isFile(p) {
  try { return statSync(p).isFile(); } catch { return false; }
}
function isDir(p) {
  try { return statSync(p).isDirectory(); } catch { return false; }
}

export function invokeClientAdapter({
  adapter,
  name,
  launcher,
  remove = false,
  anyInstall = false,
  shouldWrite = () => true,
  backedUp = new Map(),
  platform = process.platform,
  writeBytesFn = writeAtomicBytes,
  editJsonFn = editJsonMcpServers,
  editTomlFn = editTomlMcpServer,
  copyFileAclSyncFn = copyFileAclSync,
}) {
  const rep = {
    client: adapter.id,
    status: null,
    found: false,
    applied: false,
    path: adapter.path,
    backup: null,
    detail: null,
  };
  if (adapter.unsupported) {
    rep.status = 'unsupported';
    rep.detail = adapter.reason;
    return rep;
  }
  try {
    const dirOk = adapter.presenceDir ? isDir(adapter.presenceDir) : true;
    const fileOk = isFile(adapter.path);
    const found = adapter.requireFile ? fileOk : (dirOk || fileOk);
    rep.found = Boolean(found);
    if (!found) {
      rep.status = 'not_found';
      rep.detail = 'client configuration was not found';
      return rep;
    }
    for (let attempt = 1; attempt <= 2; attempt++) {
      const existed = isFile(adapter.path);
      const orig = existed ? readFileSync(adapter.path) : Buffer.alloc(0);
      const res = adapter.format === 'json'
        ? editJsonFn({ bytes: orig, name, desired: adapter.entry, launcher, remove, anyInstall, platform })
        : editTomlFn({ bytes: orig, name, desired: adapter.entry, launcher, remove, anyInstall, platform });
      rep.status = res.status;
      if (res.status === 'kept_other_install') {
        rep.detail = 'entry points to another installation; use -IncludeOtherInstalls to remove it';
      }
      if (!res.changed) return rep;
      if (!shouldWrite(adapter.path)) return rep;

      let newBackup = null;
      if (existed && !backedUp.has(adapter.path)) {
        newBackup = newConfigBackup(adapter.path, { platform, copyFileAclSyncFn });
      }
      const guard = () => {
        const nowExisted = isFile(adapter.path);
        const now = nowExisted ? readFileSync(adapter.path) : Buffer.alloc(0);
        return nowExisted === existed && Buffer.compare(now, orig) === 0;
      };
      let wrote = false;
      try {
        wrote = writeBytesFn(adapter.path, res.bytes, { guard });
      } catch (writeErr) {
        if (newBackup) { try { rmSync(newBackup, { force: true }); } catch {} }
        throw writeErr;
      }
      if (!wrote) {
        if (newBackup) { try { rmSync(newBackup, { force: true }); } catch {} }
        if (attempt < 2) { sleepSync(150); continue; }
        rep.status = 'error';
        rep.detail = 'configuration changed while it was being edited (concurrent writer); nothing was written';
        return rep;
      }
      if (newBackup) backedUp.set(adapter.path, newBackup);
      if (backedUp.has(adapter.path)) rep.backup = backedUp.get(adapter.path);

      let after = null;
      try { after = readFileSync(adapter.path); } catch { after = null; }
      const stateOk = content => {
        try {
          const st = getEntryState(adapter, content, name, platform);
          return remove ? !st.present : (st.present && st.matches);
        } catch { return false; }
      };
      const backupNote = rep.backup ? `; backup: ${rep.backup}` : '';
      if (after !== null && Buffer.compare(after, res.bytes) === 0) {
        if (stateOk(after)) { rep.applied = true; return rep; }
        const stillOurs = () => {
          try { return isFile(adapter.path) && Buffer.compare(readFileSync(adapter.path), res.bytes) === 0; }
          catch { return false; }
        };
        let restored = false;
        if (stillOurs()) {
          if (existed) restored = Boolean(writeBytesFn(adapter.path, orig, { guard: stillOurs }));
          else {
            try { rmSync(resolveWriteTargetPath(adapter.path), { force: true }); } catch {}
            restored = !isFile(adapter.path);
          }
        }
        rep.status = 'error';
        rep.detail = restored
          ? 'written file failed verification; the original content was restored'
          : `written file failed verification and was changed by another program meanwhile; not restored${backupNote}`;
        return rep;
      }
      if (after !== null && stateOk(after)) {
        rep.applied = true;
        rep.detail = 'the file was changed by another program right after the write; the entry is in place';
        return rep;
      }
      rep.status = 'error';
      rep.detail = `configuration was changed by another program right after the write (concurrent writer); the file was not restored and was left as that program wrote it${backupNote}`;
      return rep;
    }
  } catch (err) {
    rep.status = 'error';
    rep.detail = err.message;
  }
  return rep;
}

export function detectRunningClientProcesses(platform = process.platform, { execFileSyncFn = execFileSync } = {}) {
  const targets = ['claude', 'codex', 'kimi', 'agy', 'Antigravity'];
  try {
    if (platform === 'win32') {
      const out = execFileSyncFn('tasklist.exe', ['/fo', 'csv', '/nh'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true, timeout: 3000 });
      const found = new Set();
      for (const line of out.split(/\r?\n/)) {
        const m = /^"([^"]+)"/.exec(line);
        if (!m) continue;
        const base = m[1].replace(/\.exe$/i, '');
        for (const t of targets) {
          if (base.toLowerCase() === t.toLowerCase()) found.add(base);
        }
      }
      return [...found].sort();
    }
    const out = execFileSyncFn('ps', ['-ww', '-A', '-o', 'comm='], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], timeout: 3000 });
    const found = new Set();
    for (const line of out.split(/\r?\n/)) {
      const base = basename(line.trim());
      for (const t of targets) {
        if (base === t) found.add(base);
      }
    }
    return [...found].sort();
  } catch {
    return [];
  }
}

export function registerClients({
  installRoot = null,
  remove = false,
  includeOtherInstalls = false,
  clients = null,
  homeDir = null,
  whatIf = false,
  dryRun = false,
  skipLauncherCheck = false,
  platform = process.platform,
  env = process.env,
} = {}) {
  const serverName = 'widgets-bridge';
  const resolvedRoot = installRoot || defaultInstallRoot(env, platform);
  const root = assertSafeInstallRoot(resolvedRoot, platform);
  const pOps = pathOf(platform);
  const launcher = pOps.join(root, launcherNames(platform).server);
  const isPreview = Boolean(whatIf || dryRun);
  if (!remove && !skipLauncherCheck && !existsSync(launcher)) {
    throw new Error(`Launcher not found (install the Bridge first): ${launcher}`);
  }
  let envMap = null;
  let home = null;
  if (homeDir) {
    if (!pOps.isAbsolute(homeDir) || (platform === 'win32' && !/^[A-Za-z]:[\\/]/.test(homeDir))) {
      throw new Error('HomeDir must be absolute.');
    }
    home = homeDir;
  } else {
    envMap = {
      CLAUDE_CONFIG_DIR: env.CLAUDE_CONFIG_DIR,
      CODEX_HOME: env.CODEX_HOME,
      KIMI_CODE_HOME: env.KIMI_CODE_HOME,
    };
    home = defaultHomeDir(env, platform);
  }
  if (!home) throw new Error('Profile directory is unknown.');

  let adapters = getClientAdapters(home, envMap, serverName, launcher, platform);
  if (clients && clients.length > 0) {
    const known = new Set(adapters.map(a => a.id));
    const unknown = clients.filter(c => !known.has(c));
    if (unknown.length > 0) throw new Error(`Unknown client id: ${unknown.join(', ')}`);
    const wanted = new Set(clients);
    adapters = adapters.filter(a => wanted.has(a.id));
  }

  const backedUp = new Map();
  const shouldWrite = () => !isPreview;
  const reports = adapters.map(adapter => invokeClientAdapter({
    adapter,
    name: serverName,
    launcher,
    remove: Boolean(remove),
    anyInstall: Boolean(includeOtherInstalls),
    shouldWrite,
    backedUp,
    platform,
  }));

  const warnings = [];
  const running = detectRunningClientProcesses(platform);
  if (running.length > 0) {
    warnings.push(`agent client processes are running (${running.join(', ')}): an open client may rewrite its configuration from memory and silently drop the entry; close the clients before changing registration, restart them afterwards and rerun this script (status already confirms the entry survived)`);
  }

  const report = {
    action: remove ? 'remove' : 'register',
    whatIf: isPreview,
    ...(dryRun ? { dryRun: true } : {}),
    server: serverName,
    launcher,
    warnings,
    clients: reports,
  };
  const hasError = reports.some(r => r.status === 'error');
  return { report, exitCode: hasError ? 1 : 0 };
}

function copyDirRecursive(src, dest) {
  mkdirSync(dest, { recursive: true });
  for (const entry of readdirSync(src, { withFileTypes: true })) {
    const s = join(src, entry.name);
    const d = join(dest, entry.name);
    if (entry.isDirectory()) copyDirRecursive(s, d);
    else if (entry.isFile()) copyFileSync(s, d);
  }
}

export function installBridge({
  sourceRoot = null,
  installRoot = null,
  rollback = false,
  registerClients: doRegister = false,
  clientsHomeDir = null,
  dryRun = false,
  packagingDir = null,
  platform = process.platform,
  env = process.env,
  execPath = process.execPath,
  getuid = process.getuid,
} = {}) {
  const pOps = pathOf(platform);
  if (clientsHomeDir && (!pOps.isAbsolute(clientsHomeDir) || (platform === 'win32' && !/^[A-Za-z]:[\\/]/.test(clientsHomeDir)))) {
    throw new Error('ClientsHomeDir must be absolute.');
  }
  const resolvedRoot = installRoot || defaultInstallRoot(env, platform);
  const root = assertSafeInstallRoot(resolvedRoot, platform);
  if (existsSync(root)) {
    assertPrivateInstallRoot(root, { platform, getuid });
  } else if (!dryRun) {
    mkdirSync(root, { recursive: true, mode: 0o700 });
    setPrivateDirectorySecurity(root, { platform });
  }

  if (rollback) {
    const cur = readCurrent(root);
    if (!cur || !cur.previous) throw new Error('No previous version recorded; rollback impossible.');
    assertVersionId(cur.previous, 'current.json previous');
    const prevDir = join(root, 'versions', cur.previous);
    if (!existsSync(prevDir)) throw new Error(`Previous version dir missing: ${prevDir}`);
    const chk = testManifest(prevDir);
    if (!chk.ok) throw new Error(`Previous version failed manifest check: ${chk.problems.join('; ')}`);
    const nextCurrent = {
      current: cur.previous,
      previous: cur.current,
      installed_at: new Date().toISOString(),
    };
    if (!dryRun) {
      writeLaunchers(root, cur.previous, { platform, execPath });
      writeAtomicText(join(root, 'current.json'), JSON.stringify(nextCurrent, null, 2));
      writeDiscovery(root, cur.previous, { platform, env });
    }
    return {
      report: {
        action: 'rollback',
        ...(dryRun ? { dryRun: true } : {}),
        current: nextCurrent.current,
        previous: nextCurrent.previous,
        discovery: pOps.join(root, 'discovery.json'),
      },
      exitCode: 0,
    };
  }

  if (!sourceRoot) throw new Error('SourceRoot is required.');
  const tel = join(sourceRoot, 'telemetry');
  for (const d of ['bridge', 'schema', 'fixtures']) {
    if (!existsSync(join(tel, d))) throw new Error(`Source missing: ${join(tel, d)}`);
  }
  for (const f of ['server.mjs', 'cli.mjs', 'core.mjs', 'package.json']) {
    if (!existsSync(join(tel, 'bridge', f))) throw new Error(`Source missing bridge\\${f}`);
  }
  if (!existsSync(join(tel, 'bridge', 'node_modules'))) {
    throw new Error('Source bridge\\node_modules missing (run npm ci --ignore-scripts first).');
  }

  let exitCode = 0;
  if (dryRun) {
    let { id, version, files } = computeSourceVersionPlan(tel);
    if (!existsSync(join(root, 'versions', id))) {
      const sameId = findExistingVersionWithSameFiles(root, version, files);
      if (sameId) id = sameId;
    }
    const dest = join(root, 'versions', id);
    let status = 'installed';
    if (existsSync(dest)) {
      const chk = testManifest(dest);
      if (!chk.ok) throw new Error(`Version ${id} exists but fails manifest check; refusing to overwrite: ${chk.problems.join('; ')}`);
      status = 'already-present';
    }
    const cur = existsSync(root) ? readCurrent(root) : null;
    const prev = cur ? (cur.current === id ? cur.previous : cur.current) : null;
    const result = {
      action: status,
      dryRun: true,
      current: id,
      previous: prev,
      installRoot: root,
      discovery: pOps.join(root, 'discovery.json'),
    };
    if (doRegister) {
      try {
        const reg = registerClients({ installRoot: root, homeDir: clientsHomeDir, dryRun: true, skipLauncherCheck: true, platform, env });
        result.registration = reg.report.clients;
        if (reg.report.warnings.length > 0) result.registration_warnings = reg.report.warnings;
        if (reg.exitCode !== 0) exitCode = 1;
      } catch (err) {
        result.registration = [{ client: '*', status: 'error', detail: err.message }];
        exitCode = 1;
      }
    }
    return { report: result, exitCode };
  }

  const stageRoot = join(root, 'staging');
  mkdirSync(stageRoot, { recursive: true, mode: 0o700 });
  mkdirSync(join(root, 'versions'), { recursive: true, mode: 0o700 });
  let stage = join(stageRoot, randomUUID().replaceAll('-', ''));
  mkdirSync(stage, { mode: 0o700 });
  try {
    for (const d of ['bridge', 'schema', 'fixtures']) {
      copyDirRecursive(join(tel, d), join(stage, d));
    }
    const files = newManifestObject(stage);
    const pkg = JSON.parse(readFileSync(join(stage, 'bridge', 'package.json'), 'utf8'));
    let id = computeVersionIdFromFiles(files, pkg.version);
    if (!existsSync(join(root, 'versions', id))) {
      const sameId = findExistingVersionWithSameFiles(root, pkg.version, files);
      if (sameId) id = sameId;
    }
    const manifest = {
      id,
      version: pkg.version,
      created_at: new Date().toISOString(),
      files,
    };
    writeFileSync(join(stage, 'manifest.json'), JSON.stringify(manifest, null, 2), 'utf8');

    const dest = join(root, 'versions', id);
    let status = 'installed';
    if (existsSync(dest)) {
      const chk = testManifest(dest);
      if (!chk.ok) throw new Error(`Version ${id} exists but fails manifest check; refusing to overwrite: ${chk.problems.join('; ')}`);
      status = 'already-present';
    } else {
      renameSync(stage, dest);
      stage = null;
    }

    const cur = readCurrent(root);
    const prev = cur ? (cur.current === id ? cur.previous : cur.current) : null;
    writeLaunchers(root, id, { platform, execPath });
    const nextCurrent = {
      current: id,
      previous: prev,
      installed_at: new Date().toISOString(),
    };
    writeAtomicText(join(root, 'current.json'), JSON.stringify(nextCurrent, null, 2));
    writeDiscovery(root, id, { platform, env });

    const result = {
      action: status,
      current: id,
      previous: prev,
      installRoot: root,
      discovery: pOps.join(root, 'discovery.json'),
    };
    if (doRegister) {
      try {
        const reg = registerClients({ installRoot: root, homeDir: clientsHomeDir, platform, env });
        result.registration = reg.report.clients;
        if (reg.report.warnings.length > 0) result.registration_warnings = reg.report.warnings;
        if (reg.exitCode !== 0) exitCode = 1;
      } catch (err) {
        result.registration = [{ client: '*', status: 'error', detail: err.message }];
        exitCode = 1;
      }
    }
    return { report: result, exitCode };
  } finally {
    if (stage && existsSync(stage)) {
      try { rmSync(stage, { recursive: true, force: true }); } catch {}
    }
  }
}

function testBridgeVersionDir(dirPath, dirName) {
  if (!testVersionId(dirName)) return false;
  const mf = join(dirPath, 'manifest.json');
  if (!existsSync(mf)) return false;
  try {
    return JSON.parse(readFileSync(mf, 'utf8')).id === dirName;
  } catch {
    return false;
  }
}

function findExistingVersionWithSameFiles(root, packageVersion, candidateFiles, filterFn = null) {
  const vroot = join(root, 'versions');
  if (!existsSync(vroot)) return null;
  const want = new Map();
  for (const f of candidateFiles) {
    if (!filterFn || filterFn(f.path)) want.set(f.path, f.sha256);
  }
  const cur = readCurrent(root);
  const entries = readdirSync(vroot, { withFileTypes: true }).filter(e => e.isDirectory()).map(e => e.name);
  if (cur?.current && entries.includes(cur.current)) {
    entries.splice(entries.indexOf(cur.current), 1);
    entries.unshift(cur.current);
  }
  for (const name of entries) {
    const vdir = join(vroot, name);
    if (!testBridgeVersionDir(vdir, name)) continue;
    try {
      const m = JSON.parse(readFileSync(join(vdir, 'manifest.json'), 'utf8'));
      if (m.version !== packageVersion || !Array.isArray(m.files)) continue;
      const have = new Map();
      for (const f of m.files) {
        if (!filterFn || filterFn(f.path)) have.set(f.path, f.sha256);
      }
      if (have.size !== want.size) continue;
      let match = true;
      for (const [k, v] of want) {
        if (have.get(k) !== v) { match = false; break; }
      }
      if (match && testManifest(vdir).ok) return name;
    } catch {}
  }
  return null;
}

export function getRunningNodeCommandLines(platform = process.platform, { execFileSyncFn = execFileSync } = {}) {
  try {
    if (platform === 'win32') {
      const out = execFileSyncFn('powershell.exe', [
        '-NoProfile', '-NonInteractive', '-Command',
        "Get-CimInstance Win32_Process -Filter \"Name = 'node.exe'\" -ErrorAction SilentlyContinue | ForEach-Object { $_.CommandLine }"
      ], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true, timeout: 5000 });
      return out.split(/\r?\n/).map(s => s.trim()).filter(Boolean);
    }
    const out = execFileSyncFn('ps', ['-ww', '-A', '-o', 'args='], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], timeout: 3000 });
    return out.split(/\r?\n/).map(s => s.trim()).filter(s => s.includes('node'));
  } catch {
    return [];
  }
}

export function uninstallBridge({
  installRoot = null,
  keepVersion = [],
  keepRegistration = false,
  clientsHomeDir = null,
  dryRun = false,
  platform = process.platform,
  env = process.env,
  getRunningNodeCommandLinesFn = getRunningNodeCommandLines,
} = {}) {
  const pOps = pathOf(platform);
  const resolvedRoot = installRoot || defaultInstallRoot(env, platform);
  const root = assertSafeInstallRoot(resolvedRoot, platform);
  const removed = [];
  const deferred = [];
  const kept = [];
  const foreign = [];
  if (!existsSync(root)) {
    return {
      report: { removed, deferred, kept, foreign, ...(dryRun ? { dryRun: true } : {}), note: 'nothing installed' },
      exitCode: 0,
    };
  }
  const vroot = pOps.join(root, 'versions');
  const markers = [
    'current.json', 'bridge-cli.cmd', 'bridge-server.cmd',
    'widgets-bridge.cmd', 'widgets-bridge-server.cmd',
    'widgets-bridge', 'widgets-bridge-server', 'discovery.json'
  ];
  const hasMarker = markers.some(m => existsSync(join(root, m)));
  let hasVersion = false;
  if (existsSync(vroot)) {
    for (const e of readdirSync(vroot, { withFileTypes: true })) {
      if (e.isDirectory() && testBridgeVersionDir(join(vroot, e.name), e.name)) {
        hasVersion = true;
        break;
      }
    }
  }
  if (!hasMarker && !hasVersion) {
    return {
      report: { removed, deferred, kept, foreign, ...(dryRun ? { dryRun: true } : {}), note: 'not a Bridge install root; nothing removed' },
      exitCode: 0,
    };
  }

  let registration = null;
  let registrationWarnings = [];
  if (!keepRegistration) {
    try {
      const reg = registerClients({ installRoot: root, remove: true, homeDir: clientsHomeDir, dryRun, platform, env });
      registration = reg.report.clients;
      registrationWarnings = reg.report.warnings;
    } catch (err) {
      registration = [{ client: '*', status: 'error', detail: err.message }];
    }
  }

  const filesToRemove = [
    'bridge-server.cmd', 'bridge-cli.cmd',
    'widgets-bridge-server.cmd', 'widgets-bridge.cmd',
    'widgets-bridge-server', 'widgets-bridge',
    'discovery.json', 'current.json'
  ];
  for (const f of filesToRemove) {
    const p = join(root, f);
    if (existsSync(p)) {
      if (!dryRun) rmSync(p, { force: true });
      removed.push(f);
    }
  }

  const keepSet = new Set(keepVersion);
  if (existsSync(vroot)) {
    const commandLines = getRunningNodeCommandLinesFn(platform);
    for (const e of readdirSync(vroot, { withFileTypes: true })) {
      if (!e.isDirectory()) continue;
      const vFull = pOps.join(vroot, e.name);
      const relName = pOps.join('versions', e.name);
      if (!testBridgeVersionDir(vFull, e.name)) {
        foreign.push(relName);
        continue;
      }
      if (keepSet.has(e.name)) {
        kept.push(e.name);
        continue;
      }
      const needle = vFull.replace(/[\\/]+$/, '') + pOps.sep;
      const inUse = commandLines.some(cmd =>
        isCaseInsensitive(platform)
          ? cmd.toLowerCase().includes(needle.toLowerCase())
          : cmd.includes(needle)
      );
      if (inUse) {
        deferred.push({ version: e.name, reason: 'in_use_by_running_process', dirStillExists: true });
        continue;
      }
      if (dryRun) {
        removed.push(relName);
        continue;
      }
      try {
        rmSync(vFull, { recursive: true, force: true });
        if (existsSync(vFull)) throw new Error('IOException');
        removed.push(relName);
      } catch (err) {
        deferred.push({ version: e.name, reason: err.code || 'IOException', dirStillExists: existsSync(vFull) });
      }
    }
  }

  const st = join(root, 'staging');
  if (!dryRun && existsSync(st)) {
    try { rmSync(st, { recursive: true, force: true }); } catch {}
  }
  if (!dryRun && deferred.length === 0 && kept.length === 0) {
    if (existsSync(vroot) && readdirSync(vroot).length === 0) {
      try { rmSync(vroot, { recursive: true, force: true }); } catch {}
    }
    if (existsSync(root) && readdirSync(root).length === 0) {
      try { rmSync(root, { recursive: true, force: true }); removed.push('<InstallRoot>'); } catch {}
    }
  } else if (dryRun && deferred.length === 0 && kept.length === 0 && foreign.length === 0) {
    removed.push('<InstallRoot>');
  }

  const result = {
    ...(dryRun ? { dryRun: true } : {}),
    removed,
    deferred,
    kept,
    foreign,
  };
  let exitCode = 0;
  if (registration !== null) {
    result.registration = registration;
    if (registrationWarnings.length > 0) result.registration_warnings = registrationWarnings;
    if (registration.some(c => c.status === 'error')) {
      result.partial = true;
      exitCode = 1;
    }
  }
  return { report: result, exitCode };
}

export function testBridgeHealth({
  installRoot = null,
  dryRun = false,
  platform = process.platform,
  env = process.env,
  execPath = process.execPath,
  getuid = process.getuid,
} = {}) {
  const checks = {};
  let ok = true;
  const fail = (k, m) => { checks[k] = `FAIL: ${m}`; ok = false; };
  const resolvedRoot = installRoot || defaultInstallRoot(env, platform);
  try {
    const root = assertSafeInstallRoot(resolvedRoot, platform);
    if (existsSync(root)) {
      const acl = testPrivateDirectory(root, { platform, getuid });
      if (acl.ok) {
        checks.acl = platform === 'win32'
          ? 'ok (owner and allow ACEs: current user, SYSTEM, Administrators)'
          : 'ok (owner: current uid, mode: 0700)';
      } else {
        fail('acl', acl.problems.join('; '));
      }
    }
    const cur = readCurrent(root);
    if (!cur) {
      fail('current.json', 'missing');
    } else {
      checks.current = cur.current;
      checks.previous = cur.previous;
      assertVersionId(cur.current, 'current.json current');
      const vdir = join(root, 'versions', cur.current);
      if (!existsSync(vdir)) {
        fail('version_dir', 'missing');
      } else {
        const m = testManifest(vdir);
        if (m.ok) checks.manifest = 'ok';
        else fail('manifest', m.problems.join('; '));
      }
      const nv = process.version;
      const major = parseInt(nv.replace(/^v/, ''), 10);
      if (major >= 20) checks.node = nv;
      else fail('node', `need >=20, got ${nv}`);

      const names = launcherNames(platform);
      for (const l of [names.cli, names.server]) {
        const lp = join(root, l);
        if (!existsSync(lp)) {
          fail(`launcher_${l}`, 'missing (run Install or Update)');
        } else if (platform !== 'win32' && process.platform !== 'win32') {
          const st = statSync(lp);
          if ((Number(st.mode) & 0o111) === 0) fail(`launcher_${l}`, 'not executable');
        }
      }

      const dpath = join(root, 'discovery.json');
      let useFacts = false;
      if (!existsSync(dpath)) {
        fail('discovery', 'discovery.json missing (run Install or Update)');
      } else {
        try {
          const d = JSON.parse(readFileSync(dpath, 'utf8'));
          const dp = [];
          if (d.kind !== 'widgets-bridge-discovery' || d.schemaVersion !== '1.0.0') dp.push('kind/schemaVersion');
          if (d.bridge?.version_id !== cur.current) dp.push(`version_id ${d.bridge?.version_id} differs from current ${cur.current}`);
          if (!d.launchers?.cli || !existsSync(d.launchers.cli)) dp.push('launchers.cli does not exist');
          if (!d.launchers?.mcp_server || !existsSync(d.launchers.mcp_server)) dp.push('launchers.mcp_server does not exist');
          useFacts = Boolean(d.commands && Object.prototype.hasOwnProperty.call(d.commands, 'facts'));
          if (d.capabilities && d.capabilities.facts !== useFacts) dp.push('capabilities.facts differs from commands.facts');
          if (d.capabilities && Object.prototype.hasOwnProperty.call(d.capabilities, 'read_diagnostics')) {
            const hasDiag = Boolean(d.commands && Object.prototype.hasOwnProperty.call(d.commands, 'diagnose'));
            const hasDiagTool = Array.isArray(d.commands?.mcp?.tools) && d.commands.mcp.tools.includes('get_read_diagnostics');
            if (d.capabilities.read_diagnostics !== hasDiag) dp.push('capabilities.read_diagnostics differs from commands.diagnose');
            if (d.capabilities.read_diagnostics !== hasDiagTool) dp.push('capabilities.read_diagnostics differs from get_read_diagnostics in commands.mcp.tools');
          }
          if (dp.length === 0) checks.discovery = 'ok';
          else fail('discovery', dp.join('; '));
        } catch (err) {
          fail('discovery', `unreadable: ${err.message}`);
        }
      }

      const cliLauncher = join(root, names.cli);
      if (!existsSync(cliLauncher)) {
        fail('launcher', `${names.cli} missing`);
      } else {
        const fx = join(vdir, 'fixtures', 'normal');
        const cliArgs = [...(useFacts ? ['facts', '--json'] : []), '--fixture', fx, '--as-of', '2026-01-01T12:00:00Z'];
        let spawnRes;
        if (platform === 'win32') {
          spawnRes = spawnSync('cmd.exe', ['/d', '/s', '/c', `""${cliLauncher}" ${cliArgs.map(a => `"${a}"`).join(' ')}"`], {
            encoding: 'utf8',
            windowsVerbatimArguments: true,
            windowsHide: true,
          });
        } else if (process.platform === 'win32') {
          // Simulated POSIX platform on a Windows host: execute the version's cli.mjs with Node directly (resolve to host drive path)
          const hostFx = resolve(fx);
          const hostArgs = [...(useFacts ? ['facts', '--json'] : []), '--fixture', hostFx, '--as-of', '2026-01-01T12:00:00Z'];
          spawnRes = spawnSync(execPath, [resolve(vdir, 'bridge', 'cli.mjs'), ...hostArgs], { encoding: 'utf8', windowsHide: true });
        } else {
          spawnRes = spawnSync(cliLauncher, cliArgs, { encoding: 'utf8' });
        }
        if (spawnRes.status !== 0) {
          fail('cli', `exit ${spawnRes.status}`);
        } else {
          try {
            const j = JSON.parse(spawnRes.stdout);
            if (j.mode === 'fixture' && j.schemaVersion === '1.0.0') {
              checks.cli = 'ok (mode=fixture, schemaVersion=1.0.0)';
            } else {
              fail('cli', `unexpected mode=${j.mode} schemaVersion=${j.schemaVersion}`);
            }
          } catch (err) {
            fail('cli', `non-JSON output: ${err.message}`);
          }
        }
      }
    }
  } catch (err) {
    fail('error', err.message);
  }
  return {
    report: {
      ok,
      ...(dryRun ? { dryRun: true } : {}),
      installRoot: resolvedRoot,
      checks,
    },
    exitCode: ok ? 0 : 1,
  };
}

// ---------- CLI Entry Point ----------
export function parseCliArgs(argv) {
  const opts = {
    command: 'install',
    sourceRoot: null,
    installRoot: null,
    rollback: false,
    registerClients: false,
    clientsHomeDir: null,
    homeDir: null,
    dryRun: false,
    whatIf: false,
    remove: false,
    includeOtherInstalls: false,
    clients: [],
    keepVersion: [],
    keepRegistration: false,
    packagingDir: null,
    platform: process.platform,
    pretty: false,
  };
  let commandSet = false;
  const subcommands = new Set(['install', 'update', 'rollback', 'uninstall', 'register', 'health']);
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    const next = argv[i + 1];
    if (!commandSet && subcommands.has(arg)) {
      commandSet = true;
      opts.command = arg;
      if (opts.command === 'rollback') {
        opts.command = 'install';
        opts.rollback = true;
      }
      continue;
    }
    if (arg === '--source-root' && next !== undefined) opts.sourceRoot = argv[++i];
    else if (arg === '--install-root' && next !== undefined) opts.installRoot = argv[++i];
    else if (arg === '--rollback') opts.rollback = true;
    else if (arg === '--register-clients') opts.registerClients = true;
    else if (arg === '--clients-home-dir' && next !== undefined) opts.clientsHomeDir = argv[++i];
    else if (arg === '--home-dir' && next !== undefined) opts.homeDir = argv[++i];
    else if (arg === '--dry-run') opts.dryRun = true;
    else if (arg === '--what-if') opts.whatIf = true;
    else if (arg === '--remove') opts.remove = true;
    else if (arg === '--include-other-installs') opts.includeOtherInstalls = true;
    else if (arg === '--clients' && next !== undefined) {
      opts.clients.push(...argv[++i].split(',').map(s => s.trim()).filter(Boolean));
    } else if (arg === '--keep-version' && next !== undefined) {
      opts.keepVersion.push(...argv[++i].split(',').map(s => s.trim()).filter(Boolean));
    } else if (arg === '--keep-registration') opts.keepRegistration = true;
    else if (arg === '--packaging-dir' && next !== undefined) opts.packagingDir = argv[++i];
    else if (arg === '--platform' && next !== undefined) opts.platform = argv[++i];
    else if (arg === '--pretty') opts.pretty = true;
    else if (arg === '--uninstall') opts.command = 'uninstall';
    else if (arg === '--health') opts.command = 'health';
    else throw new Error(`Unknown or incomplete option: ${arg}`);
  }
  return opts;
}

const isMain = process.argv[1] && resolve(fileURLToPath(import.meta.url)) === resolve(process.argv[1]);
if (isMain) {
  try {
    const opts = parseCliArgs(process.argv.slice(2));
    let res;
    if (opts.command === 'install' || opts.command === 'update') {
      res = installBridge({
        sourceRoot: opts.sourceRoot,
        installRoot: opts.installRoot,
        rollback: opts.rollback,
        registerClients: opts.registerClients,
        clientsHomeDir: opts.clientsHomeDir || opts.homeDir,
        dryRun: opts.dryRun,
        packagingDir: opts.packagingDir,
        platform: opts.platform,
      });
    } else if (opts.command === 'uninstall') {
      res = uninstallBridge({
        installRoot: opts.installRoot,
        keepVersion: opts.keepVersion,
        keepRegistration: opts.keepRegistration,
        clientsHomeDir: opts.clientsHomeDir || opts.homeDir,
        dryRun: opts.dryRun,
        platform: opts.platform,
      });
    } else if (opts.command === 'register') {
      res = registerClients({
        installRoot: opts.installRoot,
        remove: opts.remove,
        includeOtherInstalls: opts.includeOtherInstalls,
        clients: opts.clients,
        homeDir: opts.homeDir || opts.clientsHomeDir,
        whatIf: opts.whatIf,
        dryRun: opts.dryRun,
        platform: opts.platform,
      });
    } else if (opts.command === 'health') {
      res = testBridgeHealth({
        installRoot: opts.installRoot,
        dryRun: opts.dryRun,
        platform: opts.platform,
      });
    } else {
      throw new Error(`Unsupported command: ${opts.command}`);
    }
    const json = opts.pretty || opts.command === 'register' || opts.command === 'health'
      ? JSON.stringify(res.report, null, 2)
      : JSON.stringify(res.report);
    process.stdout.write(`${json}\n`);
    process.exitCode = res.exitCode;
  } catch (err) {
    process.stderr.write(`${err.message}\n`);
    process.exitCode = 1;
  } finally {
    closeSddlHelper();
  }
}
