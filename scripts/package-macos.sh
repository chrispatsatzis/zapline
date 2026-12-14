#!/bin/bash
# Builds Zapline.app and packs it as Zapline-<rid>.zip and Zapline-<rid>.dmg in artifacts/release/<version>/.
#
#   scripts/package-macos.sh 0.1.0-preview.3            # for this Mac's architecture
#   scripts/package-macos.sh 0.1.0-preview.3 osx-x64    # for Intel Macs
#
# The app carries its own .NET runtime and is ad-hoc signed, not notarized: the first time, a copy downloaded from the
# internet opens only after Open Anyway in System Settings > Privacy & Security. It needs macOS 15 or later, as .NET 10 does.
# Like the Windows packages, it doesn't contain libmpv: on Apple silicon, Zapline downloads the build lib/libmpv.lock.json pins
# (macosArm64) on first start. Without that pin it loads Homebrew's (brew install mpv) and shows an alert at launch when there is none.
set -euo pipefail

VERSION="${1:?usage: scripts/package-macos.sh <version> [osx-arm64|osx-x64]}"
ARCH="$(uname -m)"
RID="${2:-osx-${ARCH/x86_64/x64}}"
if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$ ]]; then
  echo "Version must look like 1.2.3 or 1.2.3-preview.4, not '$VERSION'" >&2
  exit 1
fi
case "$RID" in
  osx-arm64 | osx-x64) ;;
  *) echo "Runtime must be osx-arm64 or osx-x64, not '$RID'" >&2; exit 1 ;;
esac

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/artifacts/release/$VERSION"
WORK="$(mktemp -d -t zapline-macos)"
trap 'rm -rf "$WORK"' EXIT
APP="$WORK/Zapline.app"

dotnet publish "$ROOT/src/Zapline.App" -c Release -r "$RID" --self-contained \
  -p:PublishReadyToRun=true -p:Version="$VERSION" -o "$WORK/publish"

for file in Zapline Zapline.dll libAvaloniaNative.dylib libSkiaSharp.dylib; do
  if [[ ! -f "$WORK/publish/$file" ]]; then
    echo "Published app is missing $file" >&2
    exit 1
  fi
done
if [[ -n "$(find "$WORK/publish" -iname 'libmpv*' -o -iname 'libEGL.dll' | head -1)" ]]; then
  echo "The macOS package unexpectedly contains libmpv or the Windows EGL forwarder" >&2
  exit 1
fi

mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp -R "$WORK/publish/." "$APP/Contents/MacOS/"
sed -e "s/@SHORT_VERSION@/${VERSION%%-*}/g" "$ROOT/scripts/macos/Info.plist" > "$APP/Contents/Info.plist"
plutil -lint "$APP/Contents/Info.plist" >/dev/null
cp "$ROOT/LICENSE" "$ROOT/THIRD-PARTY-NOTICES.md" "$APP/Contents/Resources/"
cp -R "$ROOT/licenses" "$APP/Contents/Resources/"

# The icon, from the SVG: drawn at 1024 px with the artwork inset to Apple's icon grid (824 of 1024).
ICONSET="$WORK/Zapline.iconset"
mkdir -p "$ICONSET"
sed -e 's/width="64" height="64"/width="1024" height="1024"/' -e 's/viewBox="0 0 64 64"/viewBox="-7.75 -7.75 79.5 79.5"/' \
  "$ROOT/src/Zapline.App/Assets/Zapline.svg" > "$WORK/icon.svg"
qlmanage -t -s 1024 -o "$WORK" "$WORK/icon.svg" >/dev/null 2>&1 || true
ICON_SOURCE="$WORK/icon.svg.png"
if [[ ! -f "$ICON_SOURCE" ]]; then
  echo "QuickLook could not draw the SVG; using the 256 px PNG for the icon" >&2
  ICON_SOURCE="$ROOT/src/Zapline.App/Assets/Zapline.png"
fi
for size in 16 32 128 256 512; do
  sips -z "$size" "$size" "$ICON_SOURCE" --out "$ICONSET/icon_${size}x${size}.png" >/dev/null
  sips -z $((size * 2)) $((size * 2)) "$ICON_SOURCE" --out "$ICONSET/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/Zapline.icns"

# Ad-hoc signature: Apple silicon runs no unsigned code, and the bundle must be sealed as a whole after the edits above.
codesign --force --deep --sign - "$APP"
codesign --verify --deep --strict "$APP"

mkdir -p "$OUT"
rm -f "$OUT/Zapline-$RID.zip" "$OUT/Zapline-$RID.dmg"
ditto -c -k --keepParent "$APP" "$OUT/Zapline-$RID.zip"
STAGE="$WORK/dmg"
mkdir -p "$STAGE"
cp -R "$APP" "$STAGE/"
ln -s /Applications "$STAGE/Applications"
hdiutil create -quiet -volname Zapline -srcfolder "$STAGE" -format UDZO "$OUT/Zapline-$RID.dmg"
echo "Release files: $OUT"
