"""Run the real release generator offline with the current native package and two fixture packages."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import zipfile
import shutil

scripts = Path(__file__).resolve().parents[2] / "scripts"
root, native = map(Path, sys.argv[1:])
root.mkdir(parents=True, exist_ok=False)
number = subprocess.check_output([sys.executable, scripts / "release.py", "version"], text=True).strip()
for rid in ("win-x64", "osx-arm64", "osx-x64"):
    target = root / f"Limits-{rid}.zip"
    if native.name == target.name:
        shutil.copy(native, target)
        continue
    package = root / rid
    bundle = package if rid == "win-x64" else package / "Лимиты.app"
    exe = bundle / ("LimitsXplat.exe" if rid == "win-x64" else "Contents/MacOS/LimitsXplat")
    exe.parent.mkdir(parents=True)
    exe.write_text("stand-in for " + rid, encoding="utf-8")
    subprocess.run([sys.executable, scripts / "release.py", "inventory", bundle, package / "app-files.json", rid], check=True)
    with zipfile.ZipFile(target, "w") as archive:
        for path in package.rglob("*"):
            if path.is_file():
                archive.write(path, path.relative_to(package))
cmd = [sys.executable, scripts / "release.py", "release", root]
wrong = subprocess.run([*cmd, "v999.999.999"], capture_output=True, text=True)
assert wrong.returncode != 0 and "differs from stable project version" in wrong.stderr
assert not (root / "release-manifest.json").exists()
subprocess.run([*cmd, "v" + number], check=True)
release = json.loads((root / "release-manifest.json").read_text(encoding="utf-8"))
sums = (root / "SHA256SUMS.txt").read_text(encoding="ascii").splitlines()
for asset in release["assets"].values():
    with (root / asset["name"]).open("rb") as stream:
        sha = hashlib.file_digest(stream, "sha256").hexdigest()
    assert sha == asset["sha256"] and f"{sha}  {asset['name']}" in sums
print(f"PASS tag mismatch, all inventories, schema and 3 archive hashes: v{number}")
