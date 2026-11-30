// Worker thread of sddl-helper.mjs: owns one long-lived Windows PowerShell that answers "path -> SDDL" requests,
// so the reader can re-check owner/DACL after every file replacement without starting a process each time.
// Paths arrive as base64 (UTF-8) lines and leave nowhere: they never become script text.
import { parentPort, workerData } from 'node:worker_threads';
import { spawn } from 'node:child_process';

const ctl = new Int32Array(workerData.sab, 0, 4); // [0] state: 0 waiting, 1 answer, 2 failure; [1] answer length in bytes
const data = new Uint8Array(workerData.sab, 16);

const script = [
  "$PSModuleAutoLoadingPreference='None'",
  "$ProgressPreference='SilentlyContinue'",
  "$ErrorActionPreference='Stop'",
  '$o=[Console]::Out',
  '$u=[Security.Principal.WindowsIdentity]::GetCurrent().User',
  '$uSid=$u.Value',
  "$sAll=[Security.AccessControl.AccessControlSections]'Owner,Group,Access'",
  "$sAcc=[Security.AccessControl.AccessControlSections]'Access'",
  "$sOg=[Security.AccessControl.AccessControlSections]'Owner,Group'",
  'while(($l=[Console]::In.ReadLine()) -ne $null){',
  '  try{',
  "    if($l.StartsWith('COPY ')){",
  "      $sp=$l.Split(' ')",
  '      $src=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($sp[1]))',
  '      $dst=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($sp[2]))',
  '      $srcSd=[IO.File]::GetAccessControl($src,$sAll)',
  '      $sd=[Security.AccessControl.FileSecurity]::new()',
  '      $sd.SetSecurityDescriptorSddlForm($srcSd.GetSecurityDescriptorSddlForm($sAcc),$sAcc)',
  '      [IO.File]::SetAccessControl($dst,$sd)',
  '      $srcOg=$srcSd.GetSecurityDescriptorSddlForm($sOg)',
  '      $dstOg=[IO.File]::GetAccessControl($dst,$sOg).GetSecurityDescriptorSddlForm($sOg)',
  '      if($srcOg -ne $dstOg){',
  '        try{',
  '          $og=[Security.AccessControl.FileSecurity]::new()',
  '          $og.SetSecurityDescriptorSddlForm($srcOg,$sOg)',
  '          [IO.File]::SetAccessControl($dst,$og)',
  '        }catch{}',
  '      }',
  "      $o.WriteLine('OK 1')",
  "    }elseif($l.StartsWith('PRIVDIR ')){",
  '      $p=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($l.Substring(8)))',
  '      $sd=[Security.AccessControl.DirectorySecurity]::new()',
  '      $sd.SetSecurityDescriptorSddlForm("D:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;$uSid)",$sAcc)',
  '      [IO.Directory]::SetAccessControl($p,$sd)',
  '      try{',
  '        $og=[Security.AccessControl.DirectorySecurity]::new()',
  '        $og.SetOwner($u)',
  '        [IO.Directory]::SetAccessControl($p,$og)',
  '      }catch{}',
  "      $o.WriteLine('OK 1')",
  "    }elseif($l.StartsWith('PRIVFILE ')){",
  '      $p=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($l.Substring(9)))',
  '      $sd=[Security.AccessControl.FileSecurity]::new()',
  '      $sd.SetSecurityDescriptorSddlForm("D:PAI(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;$uSid)",$sAcc)',
  '      [IO.File]::SetAccessControl($p,$sd)',
  '      try{',
  '        $og=[Security.AccessControl.FileSecurity]::new()',
  '        $og.SetOwner($u)',
  '        [IO.File]::SetAccessControl($p,$og)',
  '      }catch{}',
  "      $o.WriteLine('OK 1')",
  '    }else{',
  '      $p=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($l))',
  '      $isDir=([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::Directory) -ne 0',
  '      $sd=if($isDir){[IO.Directory]::GetAccessControl($p,$sAll)}else{[IO.File]::GetAccessControl($p,$sAll)}',
  "      $o.WriteLine('OK '+$sd.GetSecurityDescriptorSddlForm($sAll))",
  '    }',
  "  }catch{ $o.WriteLine('ERR') }",
  '  $o.Flush()',
  '}',
].join('\n');

let child = null;
let buffer = '';
let waiting = false;

function finish(state, text = '') {
  waiting = false;
  const bytes = Buffer.from(text, 'utf8');
  const length = Math.min(bytes.length, data.length);
  data.set(bytes.subarray(0, length));
  ctl[1] = length;
  Atomics.store(ctl, 0, state);
  Atomics.notify(ctl, 0);
}

function killChild() {
  const c = child;
  child = null;
  if (c) {
    try { c.stdin?.end(); } catch {}
    try { c.kill(); } catch {}
  }
}

function ensureChild() {
  if (child) return child;
  const started = spawn(workerData.psExe, ['-NoLogo', '-NoProfile', '-NonInteractive', '-EncodedCommand', Buffer.from(script, 'utf16le').toString('base64')], {
    env: workerData.env, windowsHide: true, stdio: ['pipe', 'pipe', 'ignore'],
  });
  buffer = '';
  started.stdout.setEncoding('utf8');
  started.stdout.on('data', chunk => {
    buffer += chunk;
    const end = buffer.indexOf('\n');
    if (end === -1 || !waiting) return;
    const line = buffer.slice(0, end).replace(/^﻿/, '').trim();
    buffer = buffer.slice(end + 1);
    if (line.startsWith('OK ')) finish(1, line.slice(3)); else finish(2);
  });
  const lost = () => { if (child === started) child = null; if (waiting) finish(2); };
  started.once('error', lost);
  started.once('exit', lost);
  started.stdin.on('error', lost);
  child = started;
  return started;
}

process.on('uncaughtException', () => { try { finish(2); } catch {} });
parentPort.on('close', killChild);

parentPort.on('message', message => {
  if (message && message.op === 'close') {
    killChild();
    return;
  }
  try {
    const target = ensureChild();
    waiting = true;
    if (message.op === 'copyAcl') {
      const bSrc = Buffer.from(String(message.src), 'utf8').toString('base64');
      const bDst = Buffer.from(String(message.dst), 'utf8').toString('base64');
      target.stdin.write(`COPY ${bSrc} ${bDst}\n`);
    } else if (message.op === 'privDir') {
      target.stdin.write(`PRIVDIR ${Buffer.from(String(message.path), 'utf8').toString('base64')}\n`);
    } else if (message.op === 'privFile') {
      target.stdin.write(`PRIVFILE ${Buffer.from(String(message.path), 'utf8').toString('base64')}\n`);
    } else {
      target.stdin.write(`${Buffer.from(String(message.path), 'utf8').toString('base64')}\n`);
    }
  } catch { if (waiting) finish(2); else { Atomics.store(ctl, 0, 2); Atomics.notify(ctl, 0); } }
});
