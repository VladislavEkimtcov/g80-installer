# -*- mode: python ; coding: utf-8 -*-
"""PyInstaller spec for G80 Apps Installer (macOS .app and Windows onedir .exe).

We use ``onedir`` (both macOS ``.app`` bundle and Windows directory zipped for
distribution) rather than ``onefile`` because ``onefile`` extracts Python, Tcl/Tk,
and extension modules into a temporary folder on every launch, adding several
seconds of startup delay and triggering extra SmartScreen/antivirus scans on
Windows. ``onedir`` launches directly from the extracted directory.
"""

import os
from pathlib import Path
import re
import sys

from PyInstaller.utils.hooks import collect_submodules

REPO_ROOT = Path(SPECPATH).resolve().parent


def _read_version() -> str:
    init_text = (REPO_ROOT / "g80installer" / "__init__.py").read_text(encoding="utf-8")
    m = re.search(r'^__version__\s*=\s*"([^"]+)"', init_text, re.MULTILINE)
    if not m:
        raise RuntimeError("Could not find __version__ in g80installer/__init__.py")
    return m.group(1)


def _find_g80card_root() -> Path:
    candidates = []
    env_plat = os.environ.get("G80_PLATFORM")
    if env_plat:
        candidates.append(Path(env_plat).expanduser() / "g80card")
    candidates.append(REPO_ROOT.parent / "g80-platform" / "g80card")
    candidates.append(REPO_ROOT / "g80-platform" / "g80card")

    for cand in candidates:
        if (cand / "g80card" / "__init__.py").is_file():
            return cand.resolve()
    raise FileNotFoundError(
        "Could not locate g80card package; set G80_PLATFORM or check out g80-platform next to g80-installer."
    )


VERSION = _read_version()
G80CARD_ROOT = _find_g80card_root()
if str(G80CARD_ROOT) not in sys.path:
    sys.path.insert(0, str(G80CARD_ROOT))
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

ICON_DIR = REPO_ROOT / "build" / "icons"
if sys.platform == "darwin":
    APP_ICON = str(ICON_DIR / "g80apps.icns") if (ICON_DIR / "g80apps.icns").is_file() else None
elif sys.platform == "win32":
    APP_ICON = str(ICON_DIR / "g80apps.ico") if (ICON_DIR / "g80apps.ico").is_file() else None
else:
    APP_ICON = None

hiddenimports = sorted(
    set(
        collect_submodules("g80installer")
        + collect_submodules("g80card")
        + [
            "tkinter",
            "tkinter.ttk",
            "tkinter.filedialog",
            "tkinter.messagebox",
            "tkinter.font",
        ]
    )
)
assert "g80card" in hiddenimports, f"g80card missing from hiddenimports: {hiddenimports}"
assert "g80installer.gui" in hiddenimports, f"g80installer.gui missing: {hiddenimports}"

a = Analysis(
    [str(REPO_ROOT / "packaging" / "launch_gui.py")],
    pathex=[str(REPO_ROOT), str(G80CARD_ROOT)],
    binaries=[],
    datas=[
        (str(REPO_ROOT / "g80installer" / "keys"), "g80installer/keys"),
    ],
    hiddenimports=hiddenimports,
    hookspath=[],
    hooksconfig={},
    runtime_hooks=[],
    excludes=[],
    noarchive=False,
    optimize=0,
)

pyz = PYZ(a.pure)

exe = EXE(
    pyz,
    a.scripts,
    [],
    exclude_binaries=True,
    name="G80 Apps",
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=False,
    console=False,
    disable_windowed_traceback=False,
    argv_emulation=False,
    target_arch=None,
    codesign_identity=None,
    entitlements_file=None,
    icon=APP_ICON,
)

coll = COLLECT(
    exe,
    a.binaries,
    a.datas,
    strip=False,
    upx=False,
    upx_exclude=[],
    name="G80 Apps",
)

if sys.platform == "darwin":
    app = BUNDLE(
        coll,
        name="G80 Apps.app",
        icon=APP_ICON,
        bundle_identifier="org.g80apps.installer",
        info_plist={
            "CFBundleName": "G80 Apps",
            "CFBundleDisplayName": "G80 Apps",
            "CFBundleIdentifier": "org.g80apps.installer",
            "CFBundleShortVersionString": VERSION,
            "CFBundleVersion": VERSION,
            "NSHighResolutionCapable": True,
        },
    )
