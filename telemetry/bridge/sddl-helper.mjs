// Synchronous "path -> SDDL (owner, group, DACL)" query for the reader on Windows. A worker thread keeps one
// Windows PowerShell alive (sddl-worker.mjs); the caller blocks on a shared buffer, so a verdict after a file
// replacement costs milliseconds instead of a process start. Read-only: it only reads security descriptors.
import { Worker } from 'node:worker_threads';
import { join } from 'node:path';

const systemRoot = process.env.SystemRoot || process.env.windir || 'C:\\Windows';
const systemDrive = process.env.SystemDrive || systemRoot.slice(0, 2) || 'C:';
const system32 = join(systemRoot, 'System32');
export const whoamiExe = join(system32, 'whoami.exe');
export const psExe = join(system32, 'WindowsPowerShell', 'v1.0', 'powershell.exe');
export const cleanWinEnv = {
  SystemDrive: systemDrive,
  SystemRoot: systemRoot,
  windir: systemRoot,
  ComSpec: join(system32, 'cmd.exe'),
  PATHEXT: '.COM;.EXE;.BAT;.CMD',
  TEMP: process.env.TEMP || join(systemRoot, 'Temp'),
  TMP: process.env.TMP || join(systemRoot, 'Temp'),
  ...(process.env.USERPROFILE ? { USERPROFILE: process.env.USERPROFILE } : {}),
  ...(process.env.LOCALAPPDATA ? { LOCALAPPDATA: process.env.LOCALAPPDATA } : {}),
  ...(process.env.APPDATA ? { APPDATA: process.env.APPDATA } : {}),
  ...(process.env.ProgramData ? { ProgramData: process.env.ProgramData } : {}),
  PSModulePath: '',
};

export const FIRST_QUERY_TIMEOUT_MS = 60000; // includes cold CLR/PowerShell startup on CI runners
export const QUERY_TIMEOUT_MS = 20000;

let helper = null;

function startHelper() {
  const sab = new SharedArrayBuffer(16 + 64 * 1024);
  const worker = new Worker(new URL('./sddl-worker.mjs', import.meta.url), {
    execArgv: [],
    workerData: { sab, psExe, env: cleanWinEnv },
  });
  worker.unref();
  const current = { worker, ctl: new Int32Array(sab, 0, 4), data: new Uint8Array(sab, 16), queries: 0 };
  worker.once('error', () => { if (helper === current) helper = null; });
  worker.once('exit', () => { if (helper === current) helper = null; });
  return current;
}

export function closeSddlHelper() {
  const current = helper;
  helper = null;
  if (current) {
    try { current.worker.postMessage({ op: 'close' }); } catch {}
    current.worker.terminate().catch(() => {});
  }
}

function invokeHelperSync(message, timeoutMs = null) {
  for (let attempt = 0; attempt < 2; attempt++) {
    try {
      helper ??= startHelper();
      const current = helper;
      const isFirstQuery = current.queries === 0;
      Atomics.store(current.ctl, 0, 0);
      current.worker.postMessage(message);
      const wait = timeoutMs ?? (isFirstQuery ? FIRST_QUERY_TIMEOUT_MS : QUERY_TIMEOUT_MS);
      current.queries++;
      Atomics.wait(current.ctl, 0, 0, wait);
      const state = Atomics.load(current.ctl, 0);
      if (state === 1) {
        return { ok: true, text: Buffer.from(current.data.slice(0, current.ctl[1])).toString('utf8') };
      }
      if (state === 0) {
        closeSddlHelper(); // timeout: helper may be stuck, restart once if explicit timeoutMs was not forced
        if (timeoutMs === null && attempt === 0) continue;
      }
      return { ok: false, text: '' };
    } catch {
      closeSddlHelper();
      if (timeoutMs === null && attempt === 0) continue;
      return { ok: false, text: '' };
    }
  }
  return { ok: false, text: '' };
}

// Returns the SDDL string, or null when it could not be obtained (path missing, technical failure, timeout).
export function querySddlSync(path, timeoutMs = null) {
  if (process.platform !== 'win32') return null;
  const res = invokeHelperSync({ path }, timeoutMs);
  return res.ok ? res.text : null;
}

// Copies the Windows security descriptor (DACL including protection flags, plus Owner/Group when different and permitted)
// from srcPath to dstPath via the same long-lived PowerShell worker. Returns true on success.
export function copyFileAclSync(srcPath, dstPath, timeoutMs = null) {
  if (process.platform !== 'win32') return true;
  return invokeHelperSync({ op: 'copyAcl', src: srcPath, dst: dstPath }, timeoutMs).ok;
}

// Replaces the entire DACL of targetPath with a protected private DACL (current user, SYSTEM, Administrators)
// and sets the owner to the current user via the long-lived PowerShell worker. Returns true on success.
export function setPrivateAclSync(targetPath, { isDir = true, timeoutMs = null } = {}) {
  if (process.platform !== 'win32') return true;
  return invokeHelperSync({ op: isDir ? 'privDir' : 'privFile', path: targetPath }, timeoutMs).ok;
}
