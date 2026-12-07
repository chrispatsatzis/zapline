#!/usr/bin/env bash
# Mirror this repo to a Windows folder and run a command there with Windows tools.
# Usage: scripts/win.sh dotnet.exe test Zapline.slnx
# Why: Windows dotnet.exe is slow and flaky on \\wsl$ UNC paths, so we build from C:\.
set -euo pipefail
REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WIN_DIR="${ZAPLINE_WIN_DIR:-/mnt/c/dev/zapline}"
mkdir -p "$WIN_DIR"
rsync -a --delete \
  --exclude '.git/' --exclude 'bin/' --exclude 'obj/' --exclude 'artifacts/' \
  --exclude '.superpowers/' --exclude 'lib/win-x64/' \
  "$REPO/" "$WIN_DIR/"
cd "$WIN_DIR"
exec "$@"
