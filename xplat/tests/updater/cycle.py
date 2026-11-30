"""Exercise both published binaries through the actual archive CLI, detached helper and GUI."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time
import zipfile
import uuid

SCRIPTS = Path(__file__).resolve().parents[2] / "scripts"
WINDOWS = os.name == "nt"


def enter_windows_test_job():
    """Keep the entire fixture in an ordinary job that forbids breakaway, including on hosted runners."""
    import ctypes
    from ctypes import wintypes

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateJobObjectW.argtypes = [wintypes.LPVOID, wintypes.LPCWSTR]
    kernel.CreateJobObjectW.restype = wintypes.HANDLE
    kernel.AssignProcessToJobObject.argtypes = [wintypes.HANDLE, wintypes.HANDLE]
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    kernel.GetCurrentProcess.restype = wintypes.HANDLE
    job = kernel.CreateJobObjectW(None, None)
    if not job:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        if not kernel.AssignProcessToJobObject(job, kernel.GetCurrentProcess()):
            raise ctypes.WinError(ctypes.get_last_error())
    finally:
        kernel.CloseHandle(job)  # No KILL_ON_JOB_CLOSE. Membership lasts until the last process exits.
    try:
        subprocess.run([sys.executable, "-c", "pass"], creationflags=subprocess.CREATE_BREAKAWAY_FROM_JOB, check=True)
    except PermissionError as error:
        if error.winerror != 5:
            raise
    else:
        raise AssertionError("The fixture job unexpectedly allowed breakaway")
    print("Windows fixture: real Job Object, breakaway denied (5)", flush=True)


def package(archive, rid, number):
    env = dict(os.environ, CustomAfterMicrosoftCommonTargets=str(Path(__file__).with_name("faults.targets").resolve()))
    if WINDOWS:
        cmd = ["pwsh", "-NoProfile", "-File", SCRIPTS / "package-windows.ps1", "-Destination", archive, "-Version", number]
    else:
        cmd = ["bash", SCRIPTS / "archive-macos.sh", archive, rid, number]
    subprocess.run(cmd, check=True, env=env)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def fixture_process(pid, executable, stop=False):
    # A reported PID alone is insufficient authority to terminate a process.
    if WINDOWS:
        code = "$p=Get-Process -Id ([int]$env:TEST_PID) -ErrorAction Stop;" \
               "if ($p.Path -ne $env:TEST_EXE) {exit 2};" + ("$p.Kill();$p.WaitForExit(15000)" if stop else "")
        proc = subprocess.run(["powershell", "-NoProfile", "-Command", code],
                              env=dict(os.environ, TEST_PID=str(pid), TEST_EXE=str(executable)))
        return proc.returncode == 0
    import ctypes
    path = ctypes.create_string_buffer(4096)
    count = ctypes.CDLL("/usr/lib/libproc.dylib").proc_pidpath(pid, path, len(path))
    if count <= 0 or Path(os.fsdecode(path.value)).resolve() != executable.resolve():
        return False
    if stop:
        import signal
        os.kill(pid, signal.SIGTERM)
    return True


def interrupted_install(config, install, next_zip, confirmed):
    """Run the production file phase; leave it at the boundary before helper commit/rollback."""
    with zipfile.ZipFile(next_zip) as archive:
        release = json.loads(archive.read("app-files.json"))
        stage = config / "updates/staging" / release["version"]
        payload = stage / "payload"
        archive.extractall(payload)
    old_index = install / "app-files.json"
    marker = stage / ("healthy-" + uuid.uuid4().hex)
    plan = dict(parent=0, install=str(install), payload=str(payload), log=str(config / "updates/update.log"),
                marker=str(marker), version=release["version"], restart=[], oldIndex=digest(old_index),
                oldFiles=json.loads(old_index.read_bytes())["files"], newIndex=digest(payload / "app-files.json"),
                newFiles=release["files"])
    (stage / "plan.json").write_text(json.dumps(plan), encoding="utf-8")
    code = "$ErrorActionPreference='Stop';$plan=[IO.File]::ReadAllText($env:TEST_PLAN)|ConvertFrom-Json;" \
           "$phase='install';& ([ScriptBlock]::Create([IO.File]::ReadAllText($env:TEST_PHASE)))"
    subprocess.run(["powershell", "-NoProfile", "-NonInteractive", "-Command", code], check=True,
                   env=dict(os.environ, TEST_PLAN=str(stage / "plan.json"),
                            TEST_PHASE=str(SCRIPTS.parent / "packaging/update/replace-files.ps1")))
    assert digest(install / "LimitsXplat.exe") == release["files"]["LimitsXplat.exe"]
    if confirmed:
        shutil.copyfile(next_zip, stage / "package.zip")
        (stage / "child.pid").write_text("12345")
        marker.write_text("12345 " + release["version"])
    return stage


def cycle(root, n, next_zip, current, following, case):
    root.mkdir(parents=True)
    install = root / "installed widget"
    config = root / "profile"
    config.mkdir()
    install.mkdir()
    with zipfile.ZipFile(n) as archive:
        if WINDOWS:
            archive.extractall(install)
        else:
            subprocess.run(["/usr/bin/ditto", "-x", "-k", n, install], check=True)
    exe = install / ("LimitsXplat.exe" if WINDOWS else "Лимиты.app/Contents/MacOS/LimitsXplat")
    foreign = install / "Мой файл.txt"
    foreign.write_bytes(b"foreign data\n")
    prefs = dict(schemaVersion=1, theme="dark", hidden=True, providerDefaults="opt-in", futureOption={"x": [2, 1]},
                 autoInstallUpdates=False, checkUpdates=False)
    if case == "slow":
        prefs["services"] = {"claude": {"enabled": True, "timeoutSeconds": 180}}
    state = config / "state.json"
    state.write_text(json.dumps(prefs), encoding="utf-8")
    original = state.read_bytes()
    log = config / "updates/update.log"
    env = dict(os.environ, LIMITS_ISOLATED_DESKTOP="1")
    env.pop("LIMITS_TEST_FAIL_ARGUMENT", None)
    if case in ("probe", "rollback"):
        env["LIMITS_TEST_FAIL_ARGUMENT"] = "--update-probe" if case == "probe" else "--update-health"
    checksum = "0" * 64 if case == "checksum" else digest(next_zip)
    profile_args = ["--config-dir", config, "--telemetry-dir", root / "telemetry"]
    # The successful update also exercises CLI forwarding and the concurrent GUI probe
    # next to a real writer holding the profile and telemetry lease.
    if case == "slow":
        env["LIMITS_TEST_SLOW_PROVIDER"] = str(root / "provider")
        # Use N+1 itself as the stub CLI after installation (test-only module initializer).
        profile_args.extend(["--claude-command", exe])
    if case == "success":
        orphan = config / "updates/staging" / following
        orphan.mkdir(parents=True)
        (orphan / "package.zip").write_bytes(b"incomplete")
        if WINDOWS:
            (install / "LICENSE.txt").unlink()
    owner = None
    pid = None
    try:
        successful = case in ("success", "slow", "recover", "recover-retry", "confirmed")
        if case == "recover-failed":
            stage = interrupted_install(config, install, next_zip, False)
            backup = install / ".limits-update-backup"
            identity = (backup / "transaction").read_bytes()
            saved = digest(backup / "original/LimitsXplat.exe")
            (install / "LICENSE.txt").write_bytes(b"unexpected local edit")
            owner = subprocess.Popen([exe, *profile_args], env=env)
            assert owner.wait(timeout=30) == 0, "Startup did not hand off recovery"
            # ReportUpdate runs in the resumed GUI after it declines another automatic attempt.
            def wait_for_diagnostic(offset):
                deadline = time.monotonic() + 25
                text = ""
                while time.monotonic() < deadline:
                    text = log.read_text(encoding="utf-8-sig")[offset:] if log.exists() else ""
                    if re.search(r"Ошибка восстановления: .*SHA-256 mismatch: .*LICENSE\.txt", text):
                        return text
                    time.sleep(.1)
                raise AssertionError("No running widget reported the recovery failure: " + text)

            text = wait_for_diagnostic(0)
            pid = int(re.search(r"PID=(\d+)", text)[1])
            assert fixture_process(pid, exe, stop=True)
            pid = None
            handoff = (stage / "recovery.json").read_bytes()
            offset = len(log.read_text(encoding="utf-8-sig"))
            owner = subprocess.Popen([exe, *profile_args], env=env)
            wait_for_diagnostic(offset)
            assert owner.poll() is None and (stage / "recovery.json").read_bytes() == handoff
            assert (backup / "transaction").read_bytes() == identity and digest(backup / "original/LimitsXplat.exe") == saved
            assert (stage / "plan.json").is_file() and (stage / "payload/LimitsXplat.exe").is_file()
            assert (install / "LICENSE.txt").read_bytes() == b"unexpected local edit"
            print("PASS recover-failed: widget resumed, next startup stayed running, backup and staging retained", flush=True)
            return
        if case in ("recover", "recover-retry", "confirmed"):
            stage = interrupted_install(config, install, next_zip, case == "confirmed")
            if case == "recover-retry":
                # Replay from a mixed tree, as after interruption half way through restoration.
                (install / "LICENSE.txt").unlink()
                saved_index = install / ".limits-update-backup/original/app-files.json"
                os.replace(saved_index, install / "app-files.json")
            else:
                # Normal GUI entry must repair an interrupted update without another archive command.
                args = [exe, *profile_args]
                if case == "confirmed":
                    args.extend(["--apply-update-zip", next_zip, "--sha256", checksum])
                proc = subprocess.Popen(args, env=env)
                try:
                    assert proc.wait(timeout=25) == 0
                finally:
                    if proc.poll() is None:
                        proc.kill()
                        proc.wait()
                deadline = time.monotonic() + 45
                while time.monotonic() < deadline:
                    text = log.read_text(encoding="utf-8-sig") if log.exists() else ""
                    match = re.search(r"после восстановления. PID=(\d+)", text)
                    if match:
                        pid = int(match[1])
                        break
                    time.sleep(.1)
                assert pid and fixture_process(pid, exe) and not stage.exists(), text
                with zipfile.ZipFile(next_zip if case == "confirmed" else n) as expected:
                    assert digest(exe) == json.loads(expected.read("app-files.json"))["files"]["LimitsXplat.exe"]
                if case == "recover":
                    assert fixture_process(pid, exe, stop=True)
                    pid = None
        requester = exe
        if case == "success":
            owner = subprocess.Popen([exe, *profile_args, "--fixture-usage", SCRIPTS.parent / "fixtures/claude-get-usage.json"], env=env)
            deadline = time.monotonic() + 30
            while not (root / "telemetry/quotas-snapshot.json").exists() and time.monotonic() < deadline and owner.poll() is None:
                time.sleep(.1)
            assert owner.poll() is None and (root / "telemetry/quotas-snapshot.json").exists(), "Original GUI did not start"
            if WINDOWS:
                # WindowsInstance elects the owner by profile and session across all executable locations.
                requester = root / "second installation" / exe.name
                requester.parent.mkdir()
                shutil.copyfile(exe, requester)
        result = None if case == "confirmed" else subprocess.run([requester, "--apply-update-zip", next_zip, "--sha256", checksum, *profile_args], env=env, timeout=255)
        if case in ("checksum", "probe"):
            assert result.returncode != 0, case
            text = log.read_text(encoding="utf-8")
            assert ("SHA-256" if case == "checksum" else "42") in text, text
        elif case != "confirmed":
            stage = config / "updates/staging"
            if result.returncode and not (stage.exists() and any(stage.iterdir())):
                raise AssertionError(log.read_text(encoding="utf-8") if log.exists() else result)
            deadline = time.monotonic() + 170
            # Leave the macOS owner unreaped until commit: a launcher may delay waitpid after GUI exit.
            while time.monotonic() < deadline:
                text = log.read_text(encoding="utf-8-sig") if log.exists() else ""
                match = re.search(r"(?:Установлена версия [^\n]+|Запущена прежняя версия[^\n]*?) PID=(\d+)", text)
                if match:
                    pid = int(match[1])
                    if not list((config / "updates/staging").iterdir()):
                        break
                time.sleep(.25)
            assert pid and fixture_process(pid, exe), text
            assert result.returncode == 0, result
            if owner is not None:
                assert owner.wait(timeout=5) == 0 and pid != owner.pid
            assert "доступен на запись текущему пользователю" in text, text
            assert (("Установлена версия " + following) if successful else "Запущена прежняя версия") in text, text
        if case == "slow":
            deadline = time.monotonic() + 10
            while not (root / "provider.started").exists() and time.monotonic() < deadline:
                time.sleep(.1)
            assert (root / "provider.started").exists(), "Slow CLI did not enter the collection"
            assert fixture_process(int((root / "provider.started").read_text()), exe), "Provider already returned"
        if case == "rollback":
            assert "не прошла проверку запуска" in text, text
        assert foreign.read_bytes() == b"foreign data\n"
        read = json.loads(state.read_text(encoding="utf-8"))
        assert all(read.get(key) == value for key, value in prefs.items()), read
        if case in ("checksum", "probe"):
            assert state.read_bytes() == original
        with zipfile.ZipFile(next_zip if successful else n) as package_zip:
            inventory = json.loads(package_zip.read("app-files.json"))
            binary_key = "LimitsXplat.exe" if WINDOWS else "Contents/MacOS/LimitsXplat"
            assert digest(exe) == inventory["files"][binary_key]
        assert not (install / ".limits-update-backup").exists()
        assert not (install / "Лимиты.app.bak").exists()
        assert not list((config / "updates/staging").iterdir())
        print(f"PASS {case}: {current} -> {following if successful else current}, profile + foreign file preserved", flush=True)
    finally:
        if case == "slow":
            (root / "provider.release").touch()
        if pid:
            assert fixture_process(pid, exe, stop=True)
        if owner is not None and owner.poll() is None:
            owner.terminate()
            owner.wait(timeout=15)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("root", type=Path)
    parser.add_argument("archive", type=Path)
    parser.add_argument("rid")
    parser.add_argument("--next-archive", type=Path)
    args = parser.parse_args()
    with zipfile.ZipFile(args.archive) as archive:
        current = json.loads(archive.read("app-files.json"))["version"]
    major, minor, patch = current.split(".")
    following = f"{major}.{minor}.{int(patch) + 1}"
    root = args.root.resolve()
    root.mkdir(parents=True, exist_ok=True)
    next_zip = args.next_archive or root / ("next/Limits-" + args.rid + ".zip")
    if args.next_archive is None:
        package(next_zip, args.rid, following)
    cases = ["checksum", "probe", "rollback", "success", "slow"]
    if WINDOWS:
        enter_windows_test_job()
        cases += ["recover", "recover-retry", "confirmed", "recover-failed"]
    for case in cases:
        cycle(root / case, args.archive.resolve(), next_zip.resolve(), current, following, case)
