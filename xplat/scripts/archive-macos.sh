#!/usr/bin/env bash
set -euo pipefail
archive=$1
rid=$2
scripts=$(cd "$(dirname "$0")" && pwd)
version=${3:-$(python3 "$scripts/release.py" version)}
[[ ! -e "$archive" ]] || { echo 'Archive already exists' >&2; exit 2; }
mkdir -p "$(dirname "$archive")"
stage=$(mktemp -d "$(dirname "$archive")/.limits-archive.XXXXXX")
trap 'rm -rf "$stage"' EXIT
mkdir "$stage/payload"
bundle="$stage/payload/Лимиты.app"
bash "$scripts/package-macos.sh" "$bundle" "$rid" "$version"
python3 "$scripts/release.py" inventory "$bundle" "$stage/payload/app-files.json" "$rid" --version "$version"
/usr/bin/ditto -c -k --norsrc "$stage/payload" "$stage/package.zip"
mv "$stage/package.zip" "$archive"
