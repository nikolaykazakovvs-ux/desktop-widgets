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


def like_ditto(path):
    """Clear the UTF-8 name flag in every header: macOS ditto stores UTF-8 names without it."""
    data = bytearray(path.read_bytes())
    with zipfile.ZipFile(path) as archive:
        entries, position = archive.infolist(), archive.start_dir
    for entry in entries:
        for offset, signature in ((position + 8, b"PK\x01\x02"), (entry.header_offset + 6, b"PK\x03\x04")):
            header = offset - (8 if signature == b"PK\x01\x02" else 6)
            assert data[header:header + 4] == signature
            flags = int.from_bytes(data[offset:offset + 2], "little") & ~0x800
            data[offset:offset + 2] = flags.to_bytes(2, "little")
        lengths = (int.from_bytes(data[position + at:position + at + 2], "little") for at in (28, 30, 32))
        position += 46 + sum(lengths)
    path.write_bytes(data)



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
            # A real macOS archive also lists its directories.
            if path.is_file() or rid != "win-x64":
                archive.write(path, path.relative_to(package))
    if rid != "win-x64":
        like_ditto(target)
cmd = [sys.executable, scripts / "release.py", "release", root]
wrong = subprocess.run([*cmd, "v999.999.999"], capture_output=True, text=True)
assert wrong.returncode != 0 and "differs from stable project version" in wrong.stderr
assert not (root / "release-manifest.json").exists()
# Staged release: macOS first, Windows added later to the same tag with unchanged macOS hashes.
subprocess.run([*cmd, "v" + number, "--rids", "osx-arm64,osx-x64"], check=True)
staged = json.loads((root / "release-manifest.json").read_text(encoding="utf-8"))
assert sorted(staged["assets"]) == ["osx-arm64", "osx-x64"], staged["assets"].keys()
assert len((root / "SHA256SUMS.txt").read_text(encoding="ascii").splitlines()) == 2
unknown = subprocess.run([*cmd, "v" + number, "--rids", "linux-x64"], capture_output=True, text=True)
assert unknown.returncode != 0 and "Unknown or repeated platforms" in unknown.stderr
subprocess.run([*cmd, "v" + number], check=True)
release = json.loads((root / "release-manifest.json").read_text(encoding="utf-8"))
sums = (root / "SHA256SUMS.txt").read_text(encoding="ascii").splitlines()
for asset in release["assets"].values():
    with (root / asset["name"]).open("rb") as stream:
        sha = hashlib.file_digest(stream, "sha256").hexdigest()
    assert sha == asset["sha256"] and f"{sha}  {asset['name']}" in sums
    if asset["name"] != "Limits-win-x64.zip":
        rid = asset["name"][len("Limits-"):-len(".zip")]
        assert staged["assets"][rid]["sha256"] == sha
print(f"PASS tag mismatch, staged macOS-first manifest, all inventories, schema and 3 archive hashes: v{number}")
