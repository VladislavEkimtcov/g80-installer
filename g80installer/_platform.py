"""Platform integration: locating g80card and OS config directories."""

import importlib
import os
import sys
from pathlib import Path
from typing import Optional

_REPO_ROOT = Path(__file__).resolve().parents[1]


def _add_g80card_dir(card_root: Path) -> bool:
    """Prepend card_root to sys.path if it contains the g80card package."""
    if (card_root / "g80card" / "__init__.py").is_file():
        s = str(card_root)
        if s not in sys.path:
            sys.path.insert(0, s)
        return True
    return False


def ensure_g80card():
    """Import and return g80card in the required lookup order.

    Order:
    1. An already-importable ``g80card`` (e.g. bundled in a frozen app).
    2. ``$G80_PLATFORM/g80card``.
    3. ``../g80-platform/g80card`` relative to this repository.
    """
    try:
        return importlib.import_module("g80card")
    except ImportError:
        pass

    env_platform = os.environ.get("G80_PLATFORM")
    if env_platform:
        cand = Path(env_platform).expanduser() / "g80card"
        if _add_g80card_dir(cand):
            return importlib.import_module("g80card")

    sibling = _REPO_ROOT.parent / "g80-platform" / "g80card"
    if _add_g80card_dir(sibling):
        return importlib.import_module("g80card")

    raise ImportError(
        "could not locate g80card (checked importable g80card, "
        "$G80_PLATFORM/g80card, and ../g80-platform/g80card)"
    )


def find_platform_root() -> Optional[Path]:
    """Return the g80-platform root directory if present on disk, else None."""
    env_platform = os.environ.get("G80_PLATFORM")
    if env_platform:
        cand = Path(env_platform).expanduser()
        if (cand / "g80card" / "g80card" / "__init__.py").is_file():
            return cand
    sibling = _REPO_ROOT.parent / "g80-platform"
    if (sibling / "g80card" / "g80card" / "__init__.py").is_file():
        return sibling
    in_repo = _REPO_ROOT / "g80-platform"
    if (in_repo / "g80card" / "g80card" / "__init__.py").is_file():
        return in_repo
    return None


def get_config_dir(platform_name: Optional[str] = None) -> Path:
    """Return the per-user config/data directory for G80 Apps Installer."""
    plat = platform_name or sys.platform
    if plat == "darwin":
        return Path.home() / "Library" / "Application Support" / "G80 Apps"
    if plat == "win32":
        appdata = os.environ.get("APPDATA")
        base = Path(appdata) if appdata else (Path.home() / "AppData" / "Roaming")
        return base / "G80 Apps"
    xdg = os.environ.get("XDG_CONFIG_HOME")
    base = Path(xdg) if xdg else (Path.home() / ".config")
    return base / "g80-apps"


g80card = ensure_g80card()
