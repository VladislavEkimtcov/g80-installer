#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$REPO_ROOT"

if [[ "$(uname -s)" != "Darwin" ]]; then
    echo "error: build_mac.sh must run on macOS" >&2
    exit 1
fi

TMP_BASE="${TMPDIR:-/tmp}"
VENV_DIR="${G80_VENV_DIR:-${TMP_BASE%/}/g80venv}"

find_python312() {
    if [[ -n "${PYTHON_BIN:-}" ]]; then
        echo "$PYTHON_BIN"
        return 0
    fi
    for cand in python3.12 python3; do
        if command -v "$cand" >/dev/null 2>&1; then
            local ver
            ver="$("$cand" -c 'import sys; print(f"{sys.version_info.major}.{sys.version_info.minor}")')"
            if [[ "$ver" == "3.12" ]]; then
                "$cand" -c 'import os, sys; print(os.path.realpath(sys.executable))'
                return 0
            fi
        fi
    done
    echo "error: Python 3.12 is required to build macOS release" >&2
    return 1
}

PY_REAL="$(find_python312)"
echo "Using Python: $PY_REAL"

if [[ ! -x "$VENV_DIR/bin/python" ]]; then
    echo "Creating virtualenv in $VENV_DIR"
    "$PY_REAL" -m venv "$VENV_DIR"
fi

if ! "$VENV_DIR/bin/python" -c "import PyInstaller" >/dev/null 2>&1; then
    echo "Installing PyInstaller into $VENV_DIR"
    "$VENV_DIR/bin/pip" install --upgrade pip pyinstaller
fi

VERSION="$("$VENV_DIR/bin/python" -c '
import re
from pathlib import Path
m = re.search(r"^__version__\s*=\s*\"([^\"]+)\"", Path("g80installer/__init__.py").read_text(), re.M)
assert m, "missing __version__"
print(m.group(1))
')"

echo "Building G80 Apps Installer v${VERSION}..."
rm -rf dist build/g80installer
"$VENV_DIR/bin/python" tools/make_app_icon.py --out-dir build/icons

"$VENV_DIR/bin/pyinstaller" --clean --noconfirm packaging/g80installer.spec

APP_PATH="dist/G80 Apps.app"
if [[ ! -d "$APP_PATH" ]]; then
    echo "error: expected $APP_PATH was not created" >&2
    exit 1
fi

# PyInstaller leaves an intermediate onedir copy alongside the .app bundle; keep dist clean.
rm -rf "dist/G80 Apps"

echo "Verifying ad-hoc code signature:"
codesign -dv "$APP_PATH" 2>&1

DMG_NAME="G80-Apps-Installer-${VERSION}.dmg"
DMG_PATH="dist/${DMG_NAME}"
STAGE_DIR="$(mktemp -d "${TMP_BASE%/}/g80dmg_stage.XXXXXX")"
trap 'rm -rf "$STAGE_DIR"' EXIT

ditto "$APP_PATH" "$STAGE_DIR/G80 Apps.app"
ln -s /Applications "$STAGE_DIR/Applications"

rm -f "$DMG_PATH"
hdiutil create \
    -volname "G80 Apps Installer" \
    -srcfolder "$STAGE_DIR" \
    -ov \
    -format UDZO \
    "$DMG_PATH"

echo "Build complete:"
du -sh "$APP_PATH" "$DMG_PATH"
