"""Build the inventory and release metadata for a packaged Limits application."""
import argparse
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import xml.etree.ElementTree as ET
import zipfile

XPLAT = Path(__file__).resolve().parents[1]
RIDS = ("win-x64", "osx-arm64", "osx-x64")
REPOSITORY = "https://github.com/nikolaykazakovvs-ux/desktop-widgets"


def version():
    return ET.parse(XPLAT / "Directory.Build.props").findtext(".//Version")


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def write_json(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def inventory(root, output, rid, number):
    files = {}
    for item in sorted(root.rglob("*")):
        if item.is_symlink():
            target = os.readlink(item)
            if rid == "win-x64" or Path(target).is_absolute() or not item.resolve(strict=True).is_relative_to(root):
                raise ValueError(f"Invalid package link: {item}")
            files[item.relative_to(root).as_posix()] = hashlib.sha256(target.encode("utf-8")).hexdigest()
        elif item.is_file() and item != output:
            files[item.relative_to(root).as_posix()] = digest(item)
    write_json(output, dict(product="limits-xplat", version=number, rid=rid, files=files))


def release(directory, tag):
    import jsonschema
    number = version()
    if tag != "v" + number or not re.fullmatch(r"(0|[1-9]\d*)(\.(0|[1-9]\d*)){2}", number):
        raise ValueError(f"Release tag {tag} differs from stable project version v{number}")
    assets = {}
    sums = []
    for rid in RIDS:
        name = f"Limits-{rid}.zip"
        archive = directory / name
        with zipfile.ZipFile(archive) as package:
            index = json.loads(package.read("app-files.json"))
            if (index["product"], index["version"], index["rid"]) != ("limits-xplat", number, rid):
                raise ValueError(f"Archive identity differs from the release: {name}")
            prefix = "" if rid == "win-x64" else "Лимиты.app/"
            executable = "LimitsXplat.exe" if rid == "win-x64" else "Contents/MacOS/LimitsXplat"
            if executable not in index["files"]:
                raise ValueError(f"No executable in {name}")
            packaged = {p.filename for p in package.infolist() if not p.is_dir()}
            if packaged != {"app-files.json", *(prefix + key for key in index["files"])}:
                raise ValueError(f"Incomplete package inventory: {name}")
            for key, sha256 in index["files"].items():
                with package.open(prefix + key) as entry:
                    if hashlib.file_digest(entry, "sha256").hexdigest() != sha256:
                        raise ValueError(f"Package hash mismatch: {name}, {key}")
        sha = digest(archive)
        assets[rid] = dict(name=name, url=f"{REPOSITORY}/releases/download/{tag}/{name}",
                           sha256=sha, sizeBytes=archive.stat().st_size)
        sums.append(f"{sha}  {name}")
    now = datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds").replace("+00:00", "Z")
    manifest = dict(schemaVersion=1, product="limits-xplat", version=number, tag=tag, publishedAt=now, assets=assets)
    schema = json.loads((XPLAT / "packaging/release-manifest.schema.json").read_text(encoding="utf-8"))
    jsonschema.Draft202012Validator(schema, format_checker=jsonschema.FormatChecker()).validate(manifest)
    write_json(directory / "release-manifest.json", manifest)
    (directory / "SHA256SUMS.txt").write_text("\n".join(sums) + "\n", encoding="ascii", newline="\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="action", required=True)
    sub.add_parser("version")
    inv = sub.add_parser("inventory")
    inv.add_argument("root", type=Path)
    inv.add_argument("output", type=Path)
    inv.add_argument("rid", choices=RIDS)
    inv.add_argument("--version", default=version())
    rel = sub.add_parser("release")
    rel.add_argument("directory", type=Path)
    rel.add_argument("tag")
    args = parser.parse_args()
    if args.action == "version":
        print(version())
    elif args.action == "inventory":
        inventory(args.root.resolve(), args.output.resolve(), args.rid, args.version)
    else:
        release(args.directory, args.tag)
