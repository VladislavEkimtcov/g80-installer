"""Block the factory software update a map card carries: the car then never offers it.

The car offers a card's update when the <version> in its .lge.upgrade.xml is the same as or newer than its own
(g80-platform docs/06 section 2). Blocking gives the card's OWN manifest the last number 000 and an old build date,
so the car finds it older: no offer, Update grey. The original is kept byte for byte beside it (BACKUP), so the
block can be taken off again. The .ver list is left alone: only the factory updater reads it.

"Own" matters on an armed card: the root then holds our manifest, and the card's own one waits in the stash for the
car to put back. The block is applied there, and STATE's hash follows.

g80card raises the version of the card's own manifest by one to make OUR offer, so a blocked manifest must be
opened before g80card.install_card and blocked again after it (apply.py does both).
"""

import os
import re
from pathlib import Path
from typing import List, Optional, Tuple, Union

from ._platform import g80card

XML = ".lge.upgrade.xml"
BACKUP = ".g80_factory_upgrade.xml"
OLD_DATE = b"2000-01-01"
_OURS_MARKER = b"G80 Apps: checked installer"
_VERSION_RE = re.compile(rb"(<(version|versionCountry)>[^<]*\.)([0-9]+)(</\2>)")
_DATE_RE = re.compile(rb"(<build-date>)[^<]*(</build-date>)")


class FactoryBlockError(g80card.CardError):
    """The block cannot be changed without losing the card's own manifest."""


def blocked_manifest(data: bytes) -> bytes:
    """The manifest with a version older than any car's; every other byte is kept."""
    if not re.search(rb"<version>[^<]*\.[0-9]+</version>", data):
        raise FactoryBlockError(f"no usable <version> in {XML}")
    out = _VERSION_RE.sub(lambda m: m.group(1) + b"0" * len(m.group(3)) + m.group(4), data)
    return _DATE_RE.sub(lambda m: m.group(1) + OLD_DATE + m.group(2), out)


def is_blocked_manifest(data: bytes) -> bool:
    return re.search(rb"<version>[^<]*\.0+</version>", data) is not None


def _read(path: Path) -> Optional[bytes]:
    try:
        return path.read_bytes() if path.is_file() else None
    except OSError:
        return None


def _state_path(root: Path) -> Path:
    return root / "g80apps" / ".installer" / "STATE"


def own_manifest(root: Path) -> Optional[Path]:
    """Where the card's own manifest is now: the stash of an armed card, else the root; None when it has none."""
    st = str(g80card.card_state(root)["state"])
    at_root = root / XML
    if st in ("armed", "disarming"):
        stashed = root / "g80apps" / ".installer" / "stash" / XML
        if stashed.is_file():
            return stashed
        # a disarm cut off after its first step: the card's own manifest is back at the root
        data = _read(at_root)
        if data is None:
            return None
        saved = _read(root / BACKUP)
        known = [h for n, h in _stash_hashes(root) if n == XML]
        if g80card.sha256_bytes(data) in known or (saved is not None and data in (saved, blocked_manifest(saved))):
            return at_root
        return None
    if not at_root.is_file():
        return None
    upgrade = root / "AppUpgrade"
    if upgrade.is_file():
        with open(upgrade, "rb") as f:
            if _OURS_MARKER in f.read(400):
                return None
    return at_root


def _stash_hashes(root: Path) -> List[Tuple[str, str]]:
    text = (_read(_state_path(root)) or b"").decode("utf-8", "replace")
    return [(p[1], p[2]) for p in (line.split() for line in text.splitlines()) if len(p) >= 3 and p[0] == "stash"]


def _follow(root: Path, own: Path, old: bytes, new: bytes) -> None:
    """The card's own manifest went from old to new: a second copy left in the stash (a disarmed card) and STATE follow."""
    left = root / "g80apps" / ".installer" / "stash" / XML
    if left != own and _read(left) == old:
        g80card.write_file_copy_first(left, new, mode=0o644)
    _set_stash_hash(root, g80card.sha256_bytes(new))


def _set_stash_hash(root: Path, sha: str) -> None:
    path = _state_path(root)
    data = _read(path)
    if data is None:
        return
    new = re.sub(rb"(?m)^(stash \.lge\.upgrade\.xml )[0-9a-f]{64}", lambda m: m.group(1) + sha.encode(), data)
    if new != data:
        g80card.write_file_copy_first(path, new, mode=0o644)


# feature: card.factory_block
def factory_update(root: Union[str, Path]) -> str:
    """"open": the car can offer the card's factory update; "blocked": it cannot; "none": the card has none."""
    own = own_manifest(Path(root))
    data = _read(own) if own is not None else None
    if data is None:
        return "none"
    return "blocked" if is_blocked_manifest(data) else "open"


def factory_manifest(root: Union[str, Path]) -> Optional[Path]:
    """The file that holds the card's true factory version (the kept original while blocked)."""
    own = own_manifest(Path(root))
    if own is not None and is_blocked_manifest(_read(own) or b""):
        saved = Path(root) / BACKUP
        return saved if saved.is_file() else None
    return own


def block(root: Union[str, Path]) -> List[Tuple[Path, str]]:
    """Block the card's factory update. Returns [(path, sha256)] to verify; [] when the card has none."""
    root = Path(root)
    own = own_manifest(root)
    if own is None:
        return []
    data = own.read_bytes()
    if is_blocked_manifest(data):
        saved = _read(root / BACKUP)
        if saved is None or blocked_manifest(saved) != data:
            raise FactoryBlockError(f"{BACKUP} does not belong to the card's {XML}")
        _follow(root, own, saved, data)
        return [(own, g80card.sha256_bytes(data)), (root / BACKUP, g80card.sha256_bytes(saved))]
    new = blocked_manifest(data)
    # the original first: from here on it is never the only copy that is being replaced
    g80card.write_file_copy_first(root / BACKUP, data, mode=0o644)
    g80card.write_file_copy_first(own, new, mode=0o644)
    _follow(root, own, data, new)
    return [(own, g80card.sha256_bytes(new)), (root / BACKUP, g80card.sha256_bytes(data))]


def unblock(root: Union[str, Path]) -> List[Tuple[Path, str]]:
    """Put the card's own manifest back byte for byte (also after a block that was cut off half way)."""
    root = Path(root)
    own = own_manifest(root)
    backup = root / BACKUP
    saved = _read(backup)
    if own is None:
        return []
    data = own.read_bytes()
    if is_blocked_manifest(data):
        if saved is None or blocked_manifest(saved) != data:
            raise FactoryBlockError(
                f"the card's own {XML} is blocked and its original ({BACKUP}) is lost; restore it from a card backup"
            )
        g80card.write_file_copy_first(own, saved, mode=0o644)
        data = saved
    if saved is not None and saved == data:
        _follow(root, own, blocked_manifest(saved), saved)
    if saved is not None:
        os.unlink(backup)      # not needed any more, or left from another map package
    return [(own, g80card.sha256_bytes(data))]
