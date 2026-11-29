// Production reader: fixed directory at startup, bounded reads, strict parse, full contract
// validation through core.mjs and a per-source last-verified cache. Read-only: never writes,
// never polls OS/providers, never launches widgets.
import { openSync, closeSync, fstatSync, lstatSync, readSync, realpathSync, existsSync, statSync } from 'node:fs';
import { isAbsolute, join, resolve, dirname, basename, sep, win32 as winPath, posix as posixPath } from 'node:path';
import { homedir } from 'node:os';
import { execFileSync } from 'node:child_process';
import { performance } from 'node:perf_hooks';
import { querySddlSync, whoamiExe, cleanWinEnv } from './sddl-helper.mjs';
import { ContractError, MAX_SNAPSHOT_BYTES, decodeUtf8Strict, parseStrictJson, validateDocument, deriveOutput, deriveApiLimitsChecked, formatInstant, nowMicros, instant } from './core.mjs';
import { diag, okDiag, fsDiag, errnoOf, contractDiag, securityDetail, allNul, scanPackageOverlays, buildDiagnostics, SOURCE_KEYS } from './diagnostics.mjs';

export const FILES = { hardware: 'hardware-snapshot.json', quotas: 'quotas-snapshot.json', api: 'api-balances-snapshot.json' };
export const RETRY = { attempts: 4, waits_ms: [1, 2, 4], deadline_ms: 25 };

export class ConfigError extends Error { constructor(message) { super(message); this.code = 'config_error'; } }

const sleepSync = ms => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
const pathOf = (platform = process.platform) => (platform === 'win32' ? winPath : posixPath);

// OS-specific local absolute path validation:
// - win32: local drive letter (^[A-Za-z]:[\\/]), no relative, UNC (\\server) or device (\\?\, \\.\) forms.
// - POSIX (darwin/linux): canonical absolute path starting with '/', without '//', '.', '..' or '\0'.
export function assertLocalAbsolute(path, platform = process.platform) {
  if (typeof path !== 'string' || path.includes('\0')) throw new ConfigError('absolute_local_directory_required');
  if (platform === 'win32') {
    if (!winPath.isAbsolute(path) || path.startsWith('\\\\') || path.startsWith('//') || !/^[A-Za-z]:[\\/]/.test(path)) {
      throw new ConfigError('absolute_local_directory_required');
    }
    return winPath.resolve(path);
  }
  if (!path.startsWith('/') || path.includes('//') || path.includes('\\')) {
    throw new ConfigError('absolute_local_directory_required');
  }
  const segments = path.split('/');
  if (segments.some(s => s === '.' || s === '..')) {
    throw new ConfigError('absolute_local_directory_required');
  }
  const normalized = path.length > 1 ? path.replace(/\/+$/, '') : '/';
  if (normalized.length < 2) throw new ConfigError('absolute_local_directory_required');
  return normalized;
}

// Mirrors AppPaths.StandardRoot() in xplat:
// - win32: %LOCALAPPDATA%\DesktopWidgets
// - darwin: ~/Library/Application Support/DesktopWidgets
// - linux: $XDG_STATE_HOME/DesktopWidgets when absolute, else ~/.local/state/DesktopWidgets
export function standardDesktopWidgetsRoot(env = process.env, platform = process.platform) {
  if (platform === 'win32') {
    return env.LOCALAPPDATA ? winPath.join(env.LOCALAPPDATA, 'DesktopWidgets') : null;
  }
  const home = env.HOME || (env === process.env && process.platform !== 'win32' ? homedir() : null);
  if (platform === 'darwin') {
    return home ? posixPath.join(home, 'Library', 'Application Support', 'DesktopWidgets') : null;
  }
  const state = env.XDG_STATE_HOME;
  if (state && posixPath.isAbsolute(state)) {
    return posixPath.join(state, 'DesktopWidgets');
  }
  return home ? posixPath.join(home, '.local', 'state', 'DesktopWidgets') : null;
}
export const standardRoot = standardDesktopWidgetsRoot;

export function standardLiveDir(env = process.env, platform = process.platform) {
  const root = standardDesktopWidgetsRoot(env, platform);
  return root ? pathOf(platform).join(root, 'telemetry') : null;
}

// --telemetry-dir -> DESKTOP_WIDGETS_TELEMETRY_DIR -> <StandardRoot>/telemetry, resolved once.
export function resolveTelemetryDir(cliDir, env = process.env, platform = process.platform) {
  const selected = cliDir || env.DESKTOP_WIDGETS_TELEMETRY_DIR || standardLiveDir(env, platform);
  if (!selected) throw new ConfigError('telemetry_directory_unresolved');
  return assertLocalAbsolute(selected, platform);
}

export const isCaseInsensitivePlatform = (platform = process.platform) => platform === 'win32' || platform === 'darwin';
export function same(a, b, platform = process.platform, { ignoreCase = false } = {}) {
  const ci = ignoreCase || isCaseInsensitivePlatform(platform);
  return ci ? a.toLowerCase() === b.toLowerCase() : a === b;
}

function nativeRealpath(p, platform = process.platform) {
  const real = realpathSync.native(p);
  if (platform !== 'win32' && sep === '\\' && /^[A-Za-z]:\\/.test(real)) {
    return real.slice(2).replaceAll('\\', '/');
  }
  return real;
}

// Canonical path of an existing or not-yet-created directory: final path of the nearest existing
// ancestor (GetFinalPathNameByHandle / realpath.native) plus the remaining tail. Expands 8.3
// aliases and resolves junctions/symlinks.
export function canonicalPath(path, platform = process.platform) {
  const pOps = pathOf(platform);
  const tail = [];
  let current = path;
  while (true) {
    try { return pOps.join(nativeRealpath(current, platform), ...tail.reverse()); }
    catch (error) {
      if (error.code !== 'ENOENT' && error.code !== 'ENOTDIR') throw new ConfigError('canonical_path_resolution_failed');
      const parent = pOps.dirname(current);
      if (parent === current) throw new ConfigError('canonical_path_resolution_failed');
      tail.push(pOps.basename(current));
      current = parent;
    }
  }
}

export function within(path, root, platform = process.platform, { ignoreCase = false } = {}) {
  const pOps = pathOf(platform);
  const s = pOps.sep;
  const r = root.replace(/[\\/]+$/, '');
  const ci = ignoreCase || isCaseInsensitivePlatform(platform);
  const np = ci ? path.toLowerCase() : path;
  const nr = ci ? r.toLowerCase() : r;
  return np === nr || np.startsWith(`${nr}${s}`);
}

export function liveTelemetryRoots(env = process.env, platform = process.platform) {
  const pOps = pathOf(platform);
  const stdRoot = standardDesktopWidgetsRoot(env, platform);
  const candidates = [
    stdRoot ? pOps.join(stdRoot, 'telemetry') : null,
    stdRoot ? pOps.join(stdRoot, 'limits-xplat', 'telemetry') : null,
    env.DESKTOP_WIDGETS_TELEMETRY_DIR,
  ];
  const roots = [];
  for (const c of candidates) {
    if (!c || !pOps.isAbsolute(c)) continue;
    try {
      roots.push(canonicalPath(assertLocalAbsolute(c, platform), platform));
    } catch {
      try { roots.push(canonicalPath(pOps.resolve(c), platform)); } catch {}
    }
  }
  return roots;
}

// status: a bridge-output read_status; diag: the exact cause for read diagnostics (never file contents).
export class ReadFailure extends Error {
  constructor(status, detail = 'unexpected_exception', info = {}) { super(status); this.status = status; this.diag = diag(status, detail, info); }
  static of(d) { const f = new ReadFailure(d.read_status); f.diag = d; return f; }
}
const RETRYABLE = new Set(['EBUSY', 'EPERM', 'EAGAIN']);

// statSync with the sharing-retry budget of the read loop: a snapshot being replaced (delete-pending, sharing
// violation) gives EPERM/EBUSY for a few milliseconds. A missing file returns undefined; every other failure is a
// ReadFailure with a regular read status, never a raw exception (which readSource used to turn into invalid_input).
function statRetrying(path, stage) {
  const started = performance.now();
  for (let attempt = 0; ; attempt++) {
    try { return statSync(path, { bigint: true, throwIfNoEntry: false }); }
    catch (error) {
      // Same policy as the read loop: non-retryable or last attempt -> its status; deadline -> transient.
      const wait = RETRY.waits_ms[attempt];
      if (!RETRYABLE.has(error?.code) || wait === undefined) throw ReadFailure.of(fsDiag(error, stage));
      if (performance.now() - started + wait >= RETRY.deadline_ms) throw new ReadFailure('transient_io_error', 'sharing_retries_exhausted', { stage, errno: errnoOf(error) });
      sleepSync(wait);
    }
  }
}

// Any authority: S-1-5-21-... (local/domain), S-1-12-1-... (Entra ID), S-1-5-5-... and so on.
export function extractSid(text) {
  const match = String(text).match(/S-1-\d+(?:-\d+)+/i);
  return match ? match[0].toUpperCase() : null;
}

let currentUserSid = null;
export function getCurrentUserSid() {
  if (currentUserSid) return currentUserSid;
  if (process.platform !== 'win32') return null;
  try {
    const out = execFileSync(whoamiExe, ['/user', '/fo', 'csv', '/nh'], {
      encoding: 'utf8',
      env: cleanWinEnv,
      timeout: 5000,
      windowsHide: true,
    });
    currentUserSid = extractSid(out);
  } catch {}
  return currentUserSid;
}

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

export function expandSddlSid(sid, currentSid) {
  if (!sid) return '';
  const s = String(sid).toUpperCase();
  if (s === 'SY') return 'S-1-5-18';
  if (s === 'BA') return 'S-1-5-32-544';
  const rid = SDDL_DOMAIN_RID_MAP[s];
  if (rid && currentSid) {
    const m = String(currentSid).toUpperCase().match(/^(S-1-5-21(?:-\d+)+)-\d+$/);
    if (m) return `${m[1]}-${rid}`;
  }
  return s;
}

export function isTrustedSid(sid, currentSid) {
  if (!sid) return false;
  const expanded = expandSddlSid(sid, currentSid);
  if (expanded === 'S-1-5-18' || expanded === 'S-1-5-32-544') return true;
  if (currentSid && expanded === String(currentSid).toUpperCase()) return true;
  return false;
}

const KNOWN_ACE_TYPES = new Set(['A', 'OA', 'XA', 'ZA', 'D', 'OD', 'XD']);
const ALLOW_ACE_TYPES = new Set(['A', 'OA', 'XA', 'ZA']);

// Top-level SDDL sections (O:, G:, D:, S:) outside parentheses, so that the DACL never includes the SACL.
function sddlSections(sddl) {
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

export function verifySddl(sddl, currentSid) {
  if (!sddl || typeof sddl !== 'string') return { ok: false, reason: 'missing_sddl' };
  const sections = sddlSections(sddl);
  if (!sections.O) return { ok: false, reason: 'missing_owner' };
  const owner = sections.O;
  if (!isTrustedSid(owner, currentSid)) return { ok: false, reason: `untrusted_owner: ${owner}` };

  if (sections.D === undefined) return { ok: false, reason: 'missing_dacl' };
  // A null DACL (NO_ACCESS_CONTROL) grants full access to everyone.
  if (/NO_ACCESS_CONTROL/i.test(sections.D)) return { ok: false, reason: 'null_dacl' };
  const daclPart = sections.D;

  const aceRegex = /\(([^)]+)\)/g;
  let match;
  while ((match = aceRegex.exec(daclPart)) !== null) {
    const parts = match[1].split(';');
    const type = parts[0]?.toUpperCase();
    if (!KNOWN_ACE_TYPES.has(type)) {
      return { ok: false, reason: `unknown_ace_type: ${type}` };
    }
    const trustee = parts[5];
    if (ALLOW_ACE_TYPES.has(type)) {
      if (!isTrustedSid(trustee, currentSid)) {
        return { ok: false, reason: `untrusted_allow_ace: ${trustee}` };
      }
    }
  }
  return { ok: true };
}

// Verdicts of owner/DACL checks: lower-cased path -> { ino, ctime, result }. Only real verdicts are stored (never
// a technical failure of the query) and only the latest identity per path, so republishing does not grow it.
export const aclVerificationCache = new Map();

// Batch form kept for callers that want several descriptors: lower-cased path -> SDDL; paths without an answer are absent.
export function fetchSddlBatch(paths) {
  const result = new Map();
  for (const path of paths ?? []) {
    const sddl = querySddlSync(path);
    if (sddl) result.set(path.toLowerCase(), sddl);
  }
  return result;
}

// POSIX privacy: owner must equal process.getuid() and no group/other permission bits may be set ((mode & 0o077) === 0).
export function verifyPosixSecurity(statObj, currentUid) {
  if (!statObj || statObj.uid === undefined || statObj.uid === null || statObj.mode === undefined || statObj.mode === null) {
    return { ok: false, reason: 'security_query_failed' };
  }
  const uid = Number(statObj.uid);
  const mode = Number(statObj.mode);
  if (!Number.isInteger(uid) || !Number.isInteger(currentUid) || uid !== currentUid) {
    return { ok: false, reason: `foreign_owner: ${uid}` };
  }
  if ((mode & 0o077) !== 0) {
    return { ok: false, reason: `non_private_mode: ${(mode & 0o777).toString(8)}` };
  }
  return { ok: true };
}

export function assertPrivateSecurity(canonicalPath, statObj, isDir = false, { platform = process.platform, getuid = process.getuid } = {}) {
  const stage = 'security_check';
  if (platform !== 'win32') {
    const currentUid = typeof getuid === 'function' ? Number(getuid()) : null;
    if (!Number.isInteger(currentUid) || !statObj) {
      throw new ReadFailure('transient_io_error', 'security_query_failed', { stage });
    }
    const result = verifyPosixSecurity(statObj, currentUid);
    if (!result.ok) {
      if (result.reason === 'security_query_failed') throw new ReadFailure('transient_io_error', 'security_query_failed', { stage });
      throw new ReadFailure('access_denied', securityDetail(result.reason), { stage });
    }
    return;
  }
  const key = canonicalPath.toLowerCase();
  const ino = statObj?.ino ?? 0n;
  const ctime = isDir ? 0 : (statObj?.ctimeMs ?? 0);
  const cached = aclVerificationCache.get(key);
  if (cached && cached.ino === ino && cached.ctime === ctime) {
    if (!cached.result.ok) throw new ReadFailure('access_denied', securityDetail(cached.result.reason), { stage });
    return;
  }
  const userSid = getCurrentUserSid();
  const sddl = userSid ? querySddlSync(canonicalPath) : null;
  // No answer (PowerShell failure, timeout, path vanished): retryable, not a verdict, never cached.
  if (!sddl) throw new ReadFailure('transient_io_error', 'security_query_failed', { stage });
  const result = verifySddl(sddl, userSid);
  aclVerificationCache.set(key, { ino, ctime, result });
  if (!result.ok) throw new ReadFailure('access_denied', securityDetail(result.reason), { stage });
}

export class TelemetryReader {
  // mode: live | fixture. In fixture mode the directory must not be inside any live root.
  constructor({ directory, mode = 'live', env = process.env, clock = null, platform = process.platform, getuid = process.getuid }) {
    this.platform = platform;
    this.getuid = getuid;
    this.directory = assertLocalAbsolute(directory, this.platform);
    this.mode = mode;
    this.env = env;
    this.clock = clock; // fixed UTC ISO string for deterministic checks, else real clock
    this.canonical = canonicalPath(this.directory, this.platform);
    // Configured path must already be canonical: 8.3 aliases, junctions or symlinks in the
    // configured path are rejected instead of silently followed.
    if (!same(this.canonical, this.directory, this.platform)) throw new ConfigError('alias_or_reparse_in_telemetry_path');
    if (mode === 'fixture') {
      const roots = liveTelemetryRoots(env, this.platform);
      if (roots.some(root => within(this.canonical, root, this.platform, { ignoreCase: true }))) {
        throw new ConfigError('fixture_live_directory_forbidden');
      }
    }
    this.cache = { hardware: null, quotas: null, api: null };
    this.verifiedDir = null; // { ino, at }: last full canonical-path verification of the directory object
    this.verifiedFiles = new Map(); // name -> { ino, ctime, at }
    this.stats = { reads: 0, retries: 0, max_attempts: 0, max_retry_elapsed_ms: 0 };
    // Verify directory security in live mode. A real verdict (untrusted owner/DACL on Windows, foreign owner or
    // non-private mode on POSIX) fails at startup; a technical failure of the query is retried on the first read
    // instead of ending a long-lived process.
    // A technical failure of the directory stat (EPERM/EBUSY/...) is not a verdict either: the first read checks again.
    this.lastDiagnostics = null;
    if (this.mode === 'live' && existsSync(this.canonical)) {
      let dirStat = null;
      try { dirStat = statRetrying(this.canonical, 'directory_check'); } catch {}
      if (dirStat) {
        try { assertPrivateSecurity(this.canonical, dirStat, true, { platform: this.platform, getuid: this.getuid }); }
        catch (error) { if (!(error instanceof ReadFailure && error.status === 'transient_io_error')) throw error; }
      }
    }
  }

  // Returns raw bytes of one snapshot, honoring the bounded retry policy for sharing collisions.
  readBytes(name) {
    const pOps = pathOf(this.platform);
    const path = pOps.join(this.directory, name);
    this.readStage = 'security_check'; // stage of the last step entered, for a non-ReadFailure exception
    // Security assertion: outside the retry loop to avoid breaking the 25ms sharing-retry deadline
    // stat failures go through the same statuses as the read loop (missing/access_denied/transient_io_error).
    if (this.mode === 'live') {
      const lastVerified = this.verifiedFiles.get(name);
      const t = performance.now();
      const fileStat = statRetrying(path, 'security_check');
      if (fileStat) {
        // Owner/DACL/POSIX mode are verified for every file identity: the first read, a replacement through rename
        // (new ino) and an in-place change (new ctime; on POSIX stat mode/uid is checked directly on every read).
        const changed = this.platform !== 'win32' || !lastVerified || lastVerified.ino !== fileStat.ino || lastVerified.ctime !== fileStat.ctimeMs;
        if (changed) {
          this.verifiedFiles.delete(name);
          assertPrivateSecurity(path, fileStat, false, { platform: this.platform, getuid: this.getuid });
          this.verifiedFiles.set(name, { ino: fileStat.ino, ctime: fileStat.ctimeMs, at: t });
        }
      }
    }
    const started = performance.now();
    let lastError = null, lastStage = 'open';
    for (let attempt = 0; attempt < RETRY.attempts; attempt++) {
      if (attempt > 0) {
        const wait = RETRY.waits_ms[attempt - 1];
        if (performance.now() - started + wait >= RETRY.deadline_ms) break;
        sleepSync(wait);
        this.stats.retries++;
      }
      this.stats.max_attempts = Math.max(this.stats.max_attempts, attempt + 1);
      let fd = null;
      let stage = 'directory_check';
      this.readStage = stage;
      try {
        // Re-check on every read: the directory and the file must still resolve to the verified
        // canonical location (catches junction/symlink substitution after startup).
        const dirLink = lstatSync(this.directory, { bigint: true });
        if (dirLink.isSymbolicLink()) throw new ReadFailure('access_denied', 'reparse_point', { stage });
        if (!dirLink.isDirectory()) throw new ReadFailure('access_denied', 'path_not_directory', { stage });
        if (this.mode === 'live' && this.platform !== 'win32') {
          this.readStage = 'security_check';
          assertPrivateSecurity(this.canonical, dirLink, true, { platform: this.platform, getuid: this.getuid });
          this.readStage = stage;
        }
        // Full canonical resolution (GetFinalPathNameByHandle / realpath.native) when the directory object changed
        // or at least once per second; a cheap lstat identity check in between.
        const t = performance.now();
        const dirInoChanged = !this.verifiedDir || this.verifiedDir.ino !== dirLink.ino;
        const dirCanonicalDue = dirInoChanged || (t - this.verifiedDir.at > 1000);
        if (dirCanonicalDue) {
          if (!same(nativeRealpath(this.directory, this.platform), this.canonical, this.platform)) throw new ReadFailure('access_denied', 'directory_identity_changed', { stage });
          if (dirInoChanged && this.mode === 'live') {
            this.readStage = 'security_check';
            assertPrivateSecurity(this.canonical, dirLink, true, { platform: this.platform, getuid: this.getuid });
            this.readStage = stage;
          }
          this.verifiedDir = {
            ino: dirLink.ino,
            at: t
          };
        }
        stage = this.readStage = 'open';
        fd = openSync(path, 'r'); // libuv default share mode: Read|Write|Delete, compatible with rename-replace
        const st = fstatSync(fd, { bigint: true });
        if (!st.isFile()) throw new ReadFailure('access_denied', 'not_regular_file', { stage });
        // The opened object must be the regular file named in the verified directory, not a link target.
        const link = lstatSync(path, { bigint: true, throwIfNoEntry: false });
        if (link && (link.isSymbolicLink() || link.ino !== st.ino)) {
          if (link.isSymbolicLink()) throw new ReadFailure('access_denied', 'reparse_point', { stage });
          const error = new Error('replaced_during_open'); error.code = 'EBUSY'; throw error; // benign race with rename-replace
        }
        if (this.mode === 'live' && this.platform !== 'win32') {
          this.readStage = 'security_check';
          assertPrivateSecurity(path, st, false, { platform: this.platform, getuid: this.getuid });
        }
        stage = this.readStage = 'read';
        const size = Number(st.size);
        if (size <= 0) throw new ReadFailure('invalid_input', 'empty_file', { stage, size_bytes: 0 });
        if (size > MAX_SNAPSHOT_BYTES) throw new ReadFailure('invalid_input', 'file_too_large', { stage, size_bytes: size });
        const buffer = Buffer.allocUnsafe(size + 1);
        let total = 0, n;
        while ((n = readSync(fd, buffer, total, buffer.length - total, total)) > 0) {
          total += n;
          if (total > MAX_SNAPSHOT_BYTES) throw new ReadFailure('invalid_input', 'file_too_large', { stage, size_bytes: total });
        }
        if (total === 0) throw new ReadFailure('invalid_input', 'empty_file', { stage, size_bytes: 0 });
        this.stats.max_retry_elapsed_ms = Math.max(this.stats.max_retry_elapsed_ms, performance.now() - started);
        return buffer.subarray(0, total);
      } catch (error) {
        if (error instanceof ReadFailure) throw error;
        // EBUSY/EPERM/EAGAIN: transient sharing (WinError 32/33 or delete-pending) — retry within budget;
        // everything else (and the last retryable failure) keeps its errno in the diagnostics.
        if (!RETRYABLE.has(error?.code) || attempt === RETRY.attempts - 1) throw ReadFailure.of(fsDiag(error, stage));
        lastError = error; lastStage = stage;
      } finally {
        if (fd !== null) closeSync(fd);
      }
    }
    this.stats.max_retry_elapsed_ms = Math.max(this.stats.max_retry_elapsed_ms, performance.now() - started);
    // Retry deadline reached before the last attempt: transient, as before; the last errno is kept.
    throw new ReadFailure('transient_io_error', 'sharing_retries_exhausted', { stage: lastStage, errno: errnoOf(lastError) });
  }

  // Returns { source, status, diag }: the parsed document (not yet validated) or the exact cause of the failure.
  readSource(key) {
    let bytes;
    try { bytes = this.readBytes(FILES[key]); }
    catch (error) {
      const d = error instanceof ReadFailure ? error.diag : fsDiag(error, this.readStage ?? 'read');
      return { source: null, status: d.read_status, diag: d };
    }
    const size = bytes.length;
    // A file of NUL bytes only (an unfinished or zero-filled copy, e.g. in an MSIX package overlay) stays invalid_input.
    if (allNul(bytes)) return { source: null, status: 'invalid_input', diag: diag('invalid_input', 'all_nul_bytes', { stage: 'parse', size_bytes: size, json_offset: 0 }) };
    let text;
    try { text = decodeUtf8Strict(bytes); }
    catch (error) { const d = contractDiag(error, 'decode', size); return { source: null, status: d.read_status, diag: d }; }
    try { return { source: parseStrictJson(text), status: 'ok', diag: okDiag(size) }; }
    catch (error) { const d = contractDiag(error, 'parse', size); return { source: null, status: d.read_status, diag: d }; }
  }

  // Same derivation and node-schema check as deriveOutput (an instance member so a test can inject a failure).
  apiNodeCheck(source, now, status) { return deriveApiLimitsChecked(source, now, status); }

  // One complete read of both sources and a validated bridge-output.
  read() {
    this.stats.reads++;
    const hardware = this.readSource('hardware');
    const quotas = this.readSource('quotas');
    const api = this.readSource('api');
    // Clock taken after all reads: every published timestamp precedes it.
    const generatedAt = this.clock ?? formatInstant(nowMicros());
    const now = instant(generatedAt);
    const resolveSource = (key, result, kind) => {
      if (result.status === 'ok') {
        // Full schema + clock (against the response clock) + semantic + mode validation.
        try {
          validateDocument(kind, result.source, now);
          if (result.source.mode !== this.mode) throw new ContractError('invalid_input', 'fixture/live mixing');
        } catch (error) {
          const d = contractDiag(error, 'validate', result.diag.size_bytes);
          return { source: this.cache[key], status: d.read_status, diag: d };
        }
        this.cache[key] = result.source;
        return result;
      }
      // Last verified snapshot keeps its original timestamps; never rejuvenated.
      return { source: this.cache[key], status: result.status, diag: result.diag };
    };
    const h = resolveSource('hardware', hardware, 'hardware-snapshot');
    const q = resolveSource('quotas', quotas, 'quotas-snapshot');
    const a = resolveSource('api', api, 'api-balances-snapshot');
    // A cached source was validated against an earlier clock; re-check it against this clock.
    const cachedUsed = (h.status !== 'ok' && h.source !== null) || (q.status !== 'ok' && q.source !== null) || (a.status !== 'ok' && a.source !== null);
    const output = deriveOutput(h.source, q.source, generatedAt, this.mode, h.status, q.status, !cachedUsed, a.source, a.status);
    const sources = {};
    for (const [key, r] of [['hardware', h], ['quotas', q], ['api', a]]) {
      sources[SOURCE_KEYS[key]] = { file: FILES[key], ...r.diag, cache_used: r.status !== 'ok' && r.source !== null };
    }
    // The api_limits node can still fail during derivation (conflicting pool balance, node outside its schema):
    // bridge-output then carries status error, and the same derivation is repeated here for the exact cause.
    if (output.api_limits.status === 'error' && a.source !== null) {
      try { this.apiNodeCheck(a.source, now, a.status); }
      catch (error) {
        const d = contractDiag(error, 'derive', sources.api_limits.size_bytes);
        sources.api_limits = { ...sources.api_limits, ...d, cache_used: false };
      }
    }
    this.lastDiagnostics = { generated_at: output.generated_at, sources };
    return output;
  }

  // One read plus its diagnostics document (read-diagnostics 1.1.0): the exact cause per source and, in live mode,
  // copies of the snapshots in MSIX package overlays. bridge-output itself is not changed.
  diagnose() {
    const output = this.read();
    const overlay = this.mode === 'live'
      ? scanPackageOverlays({ localAppData: this.env.LOCALAPPDATA, telemetryDir: this.directory, files: Object.values(FILES), platform: this.platform })
      : { status: 'not_applicable', scanned_packages: null, packages_with_overlay: [], copies: [], truncated: false, check_failed: false };
    return { output, diagnostics: buildDiagnostics({ mode: this.mode, generatedAt: output.generated_at, sources: this.lastDiagnostics.sources, overlay }) };
  }
}

// Explicit fixture input: a scenario directory or a pre-built bridge-output.json.
export function loadFixture(path, { asOf = null, env = process.env, platform = process.platform } = {}) {
  const pOps = pathOf(platform);
  const absolute = assertLocalAbsolute(path, platform);
  if (!existsSync(absolute)) throw new ConfigError('fixture_not_found');
  const roots = liveTelemetryRoots(env, platform);
  const canonical = canonicalPath(absolute, platform);
  if (roots.some(root => within(canonical, root, platform, { ignoreCase: true }))) {
    throw new ConfigError('fixture_live_directory_forbidden');
  }
  if (statSync(absolute).isDirectory()) return { kind: 'directory', reader: new TelemetryReader({ directory: absolute, mode: 'fixture', env, clock: asOf, platform }) };
  const bytes = (() => { const r = new TelemetryReader({ directory: pOps.dirname(absolute), mode: 'fixture', env, clock: asOf, platform }); try { return r.readBytes(pOps.basename(absolute)); } catch { throw new ConfigError('fixture_unreadable'); } })();
  let output;
  try {
    output = parseStrictJson(decodeUtf8Strict(bytes));
    if (output.mode !== 'fixture') throw new ConfigError('fixture_mode_required');
    validateDocument('bridge-output', output, asOf ? instant(asOf) : null);
  } catch (error) { throw error instanceof ConfigError ? error : new ConfigError('fixture_invalid'); }
  return { kind: 'output', output };
}
