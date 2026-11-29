#!/usr/bin/env bash
set -euo pipefail

[[ $(uname -s) == Darwin ]] || { echo 'macOS is required' >&2; exit 2; }
case "$(uname -m)" in
  arm64) rid=osx-arm64 ;;
  x86_64) rid=osx-x64 ;;
  *) echo 'Unsupported Mac architecture' >&2; exit 2 ;;
esac

rid=${2:-$rid}
case "$rid" in osx-arm64|osx-x64) ;; *) echo "Unsupported macOS target: $rid" >&2; exit 2 ;; esac

xplat=$(cd "$(dirname "$0")/.." && pwd)
version=${3:-$(python3 "$xplat/scripts/release.py" version)}
destination=${1:-"$xplat/dist/Лимиты.app"}
[[ "$destination" == *.app ]] || { echo 'Destination must end in .app' >&2; exit 2; }
if [[ -e "$destination" || -L "$destination" ]]; then
  echo "Destination already exists: $destination" >&2
  exit 2
fi
mkdir -p "$(dirname "$destination")"
parent=$(cd "$(dirname "$destination")" && pwd)
stage=$(mktemp -d "$parent/.limits-build.XXXXXX")
trap 'rm -rf "$stage"' EXIT

dotnet=${DOTNET:-$(command -v dotnet || true)}
dotnet=${dotnet:-"$HOME/.dotnet/dotnet"}
bundle="$stage/$(basename "$destination")"
mkdir -p "$bundle/Contents/MacOS" "$bundle/Contents/Resources"
"$dotnet" publish "$xplat/Limits.App/Limits.App.csproj" -c Release -r "$rid" --self-contained true \
  -p:Version="$version" --disable-build-servers -m:1 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  --artifacts-path "$stage/build" -p:DebugType=None -p:DebugSymbols=false -o "$bundle/Contents/MacOS"
find "$bundle/Contents/MacOS" -type f -name '*.pdb' -delete
mv "$bundle/Contents/MacOS/Notices" "$bundle/Contents/Resources/"
cp "$xplat/packaging/macos/Info.plist" "$bundle/Contents/Info.plist"
/usr/bin/sips -s format icns "$xplat/Limits.App/Assets/LimitsWidget.ico" --out "$bundle/Contents/Resources/LimitsWidget.icns" >/dev/null
/usr/bin/plutil -insert CFBundleShortVersionString -string "$version" "$bundle/Contents/Info.plist"
/usr/bin/plutil -insert CFBundleVersion -string "$version" "$bundle/Contents/Info.plist"
/usr/bin/plutil -lint "$bundle/Contents/Info.plist"
/usr/bin/codesign --force --sign - "$bundle"
/usr/bin/codesign --verify --deep --strict "$bundle"
mv -n "$bundle" "$parent/"
[[ ! -e "$bundle" ]] || { echo "Destination already exists: $destination" >&2; exit 2; }
printf '%s\n' "$parent/$(basename "$destination")"
