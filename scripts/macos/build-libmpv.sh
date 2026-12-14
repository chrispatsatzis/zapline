#!/bin/bash
# Builds libmpv and its dependencies for Apple silicon with IINA's deps-buildscripts at a pinned commit, unchanged.
# The dylibs end up in <work-dir>/output/arm64.
#
#   scripts/macos/build-libmpv.sh <work-dir>
#
# Needs: brew install nasm meson autoconf automake libtool cmake pkgconf
set -euo pipefail

IINA_DEPS_REPO=https://github.com/iina/deps-buildscripts
IINA_DEPS_COMMIT=481d85063ad9dead4251fc199d3869acec6318c8
ARCH=arm64

WORK="${1:?usage: scripts/macos/build-libmpv.sh <work-dir>}"
if [[ ! -d "$WORK/.git" ]]; then
  git init -q "$WORK"
  git -C "$WORK" fetch -q --depth 1 "$IINA_DEPS_REPO" "$IINA_DEPS_COMMIT"
  git -C "$WORK" checkout -q FETCH_HEAD
fi
if [[ "$(git -C "$WORK" rev-parse HEAD)" != "$IINA_DEPS_COMMIT" ]]; then
  echo "$WORK isn't deps-buildscripts at $IINA_DEPS_COMMIT" >&2
  exit 1
fi

bash "$WORK/build.sh" "$ARCH"
bash "$WORK/fix-install-names.sh" "$ARCH"

OUT="$WORK/output/$ARCH"
# IINA's app supplies the rpath to its Frameworks folder; Zapline's .NET host doesn't, so each dylib looks next to itself.
for f in "$OUT"/*.dylib; do
  if ! otool -l "$f" | grep -q "path @loader_path "; then
    install_name_tool -add_rpath @loader_path "$f" 2>/dev/null
  fi
  codesign --force --sign - "$f" 2>/dev/null
done

bad=0
for f in "$OUT"/*.dylib; do
  name="$(basename "$f")"
  [[ "$(lipo -archs "$f")" == "$ARCH" ]] || { echo "$name: $(lipo -archs "$f"), not $ARCH" >&2; bad=1; }
  codesign --verify "$f" || bad=1
  while read -r dep; do
    case "$dep" in
      /usr/lib/* | /System/*) ;;
      @rpath/*) [[ -f "$OUT/${dep#@rpath/}" ]] || { echo "$name: $dep isn't in $OUT" >&2; bad=1; } ;;
      *) echo "$name: links $dep" >&2; bad=1 ;;
    esac
  done < <(otool -L "$f" | tail -n +2 | awk '{print $1}')
done
[[ $bad -eq 0 ]] || exit 1

python3 -I -c '
import ctypes, sys
v = ctypes.CDLL(sys.argv[1]).mpv_client_api_version()
print(f"Loaded {sys.argv[1]}: client API {v >> 16}.{v & 0xffff}")
' "$OUT/libmpv.2.dylib"
echo "$(ls "$OUT"/*.dylib | wc -l | tr -d ' ') dylibs, $(du -sh "$OUT" | awk '{print $1}')"
