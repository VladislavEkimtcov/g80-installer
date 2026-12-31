"""Card and USB stick recognition, software version parsing, and C5 report reading."""

from dataclasses import dataclass, field
import os
from pathlib import Path
import re
import shutil
from typing import Dict, List, Optional, Tuple, Union

from ._platform import g80card
from .factory import factory_manifest, factory_update


_OEM_MARKERS = ("IBOX.tar", "essentials", "Data", "HU")
_OURS_MARKER = b"G80 Apps: checked installer"
_XML_VERSION_RE = re.compile(r"<version>([^<]+)</version>")
_STAMP_RE = re.compile(r"_(\d{8}_\d{6})(?:_\d+)?$")
_THIS_CARD_VER_RE = re.compile(r"this card installs shell ([^\s,]+),\s*launcher ([^\s,]+)")
_ON_UNIT_VER_RE = re.compile(r"on this unit:\s*shell ([^\s,]+),\s*launcher ([^\s,]+)")
_RESULT_LINE_RE = re.compile(r"^RESULT:\s*(.+)$", re.MULTILINE)


class RecognizeError(RuntimeError):
    """Raised when a mount path does not exist or cannot be inspected."""


@dataclass(frozen=True)
class CarReport:
    """Newest on-car installer report (spec 70 section 11 / contract C5)."""

    folder: str
    result_code: Optional[str]
    result_text: Optional[str]
    shell_version: Optional[str]
    launcher_version: Optional[str]
    status: str  # "installed" | "restored" | "not_installed" | "unknown"


@dataclass(frozen=True)
class CardInfo:
    """Inspection result for a mounted SD card, USB stick, or folder."""

    mount: str
    kind: str  # "map_card" | "apps_card" | "blank" | "magic"
    medium: str  # "sd" | "usb"
    card_sw_version: Optional[str]
    card_state: str
    action: str
    apps: List[str]
    g80cp_off: bool
    armed_shell_version: Optional[str]
    armed_launcher_version: Optional[str]
    car_report: Optional[CarReport]
    free_bytes: int
    total_bytes: int
    problems: List[str] = field(default_factory=list)
    # app id -> the package version this installer put there (g80apps/<id>/.package.json); None when unknown
    app_versions: Dict[str, Optional[str]] = field(default_factory=dict)
    # app id -> the name in its app.json on the card (shown when no source lists the app)
    app_names: Dict[str, str] = field(default_factory=dict)
    # preferred launcher tile order from g80apps/.order.json ([] = alphabetical)
    app_order: List[str] = field(default_factory=list)
    # the card's own factory update: "none" | "open" (the car can offer it) | "blocked" (factory.py)
    factory_update: str = "none"


INSTALLED_RECORD = ".package.json"
ORDER_FILE = ".order.json"
_APP_ID_RE = re.compile(r"^[a-z0-9_-]{1,32}$")


# feature: card.app_order
def read_app_order(root: Path) -> List[str]:
    """The preferred app id order from g80apps/.order.json, or [] when absent or invalid."""
    order_path = root / "g80apps" / ORDER_FILE
    if not order_path.is_file():
        return []
    try:
        import json

        if order_path.stat().st_size > 64 * 1024:
            return []
        meta = json.loads(order_path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return []
    raw = meta.get("order") if isinstance(meta, dict) else None
    if not isinstance(raw, list):
        return []
    out: List[str] = []
    seen = set()
    for item in raw:
        if isinstance(item, str) and _APP_ID_RE.match(item) and item not in seen:
            seen.add(item)
            out.append(item)
    return out


# feature: card.update_offer
def read_app_name(app_dir: Path) -> Optional[str]:
    """The "name" in g80apps/<id>/app.json, or None."""
    try:
        import json

        meta = json.loads((app_dir / "app.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    name = meta.get("name") if isinstance(meta, dict) else None
    return name.strip() if isinstance(name, str) and name.strip() else None


def read_installed_version(app_dir: Path) -> Optional[str]:
    """The version in g80apps/<id>/.package.json (written by apply), or None for a card made otherwise."""
    rec = app_dir / INSTALLED_RECORD
    if not rec.is_file():
        return None
    try:
        import json

        meta = json.loads(rec.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    ver = meta.get("version") if isinstance(meta, dict) else None
    if isinstance(ver, str) and g80card.is_valid_semver(ver) and meta.get("id") == app_dir.name:
        return ver
    return None


def _is_ours_app_upgrade(path: Path) -> bool:
    if not path.is_file():
        return False
    try:
        with open(path, "rb") as f:
            return _OURS_MARKER in f.read(400)
    except OSError:
        return False


def _parse_state_details(state_path: Path) -> Dict[str, object]:
    """Read armed shell/launcher versions and stash hashes from g80apps/.installer/STATE."""
    out: Dict[str, object] = {
        "armed_shell": None,
        "armed_launcher": None,
        "stash": {},
    }
    if not state_path.is_file():
        return out
    stash_map: Dict[str, str] = {}
    for raw in state_path.read_text(encoding="utf-8", errors="replace").splitlines():
        parts = raw.split()
        if not parts:
            continue
        if parts[0] == "armed":
            for i in range(1, len(parts) - 1):
                if parts[i] == "shell":
                    out["armed_shell"] = parts[i + 1]
                elif parts[i] == "launcher":
                    out["armed_launcher"] = parts[i + 1]
        elif parts[0] == "stash" and len(parts) >= 3:
            stash_map[parts[1]] = parts[2]
    out["stash"] = stash_map
    return out


def _read_xml_version(xml_path: Path) -> Optional[str]:
    if not xml_path.is_file():
        return None
    try:
        text = xml_path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return None
    m = _XML_VERSION_RE.search(text)
    if not m:
        return None
    val = m.group(1).strip()
    return val or None


def _own_upgrade_xml_path(root: Path, card_state_str: str, stash_map: Dict[str, str]) -> Optional[Path]:
    """Locate the card's own .lge.upgrade.xml (never our bumped one when armed)."""
    stash_xml = root / "g80apps" / ".installer" / "stash" / ".lge.upgrade.xml"
    root_xml = root / ".lge.upgrade.xml"

    if card_state_str in ("armed", "disarming"):
        if stash_xml.is_file():
            return stash_xml
        # After step 1 of a cut-off disarm, the factory .lge.upgrade.xml is back at the root.
        expected_sha = stash_map.get(".lge.upgrade.xml")
        if expected_sha and root_xml.is_file():
            try:
                if g80card.sha256_file(root_xml) == expected_sha:
                    return root_xml
            except OSError:
                pass
        return None

    if root_xml.is_file() and not _is_ours_app_upgrade(root / "AppUpgrade"):
        return root_xml
    return None


def _normalize_reported_ver(val: str) -> Optional[str]:
    cleaned = val.strip()
    if not cleaned or cleaned in ("none", "unknown"):
        return None
    return cleaned


# feature: car.report
def _read_newest_car_report(root: Path) -> Optional[CarReport]:
    probe_dir = root / "g80probe"
    if not probe_dir.is_dir():
        return None

    candidates: List[Tuple[str, int, str, Path]] = []
    for entry in probe_dir.iterdir():
        if not entry.is_dir():
            continue
        report_file = entry / "REPORT.txt"
        code_file = entry / "RESULT_CODE"
        if not report_file.is_file() and not code_file.is_file():
            continue
        m = _STAMP_RE.search(entry.name)
        stamp_key = m.group(1) if m else ""
        target = report_file if report_file.is_file() else code_file
        try:
            mtime_ns = target.stat().st_mtime_ns
        except OSError:
            mtime_ns = 0
        candidates.append((stamp_key, mtime_ns, entry.name, entry))

    if not candidates:
        return None

    candidates.sort(key=lambda item: (item[0], item[1], item[2]), reverse=True)
    newest_dir = candidates[0][3]

    report_text = ""
    if (newest_dir / "REPORT.txt").is_file():
        report_text = (newest_dir / "REPORT.txt").read_text(encoding="utf-8", errors="replace")

    result_code: Optional[str] = None
    if (newest_dir / "RESULT_CODE").is_file():
        rc = (newest_dir / "RESULT_CODE").read_text(encoding="utf-8", errors="replace").strip()
        if rc:
            result_code = rc

    result_text: Optional[str] = None
    if (newest_dir / "RESULT").is_file():
        rt = (newest_dir / "RESULT").read_text(encoding="utf-8", errors="replace").strip()
        if rt:
            result_text = rt
    if result_text is None and report_text:
        m_res = _RESULT_LINE_RE.search(report_text)
        if m_res:
            result_text = m_res.group(1).strip()

    card_shell = card_launcher = None
    m_card = _THIS_CARD_VER_RE.search(report_text)
    if m_card:
        card_shell = _normalize_reported_ver(m_card.group(1))
        card_launcher = _normalize_reported_ver(m_card.group(2))

    unit_shell = unit_launcher = None
    m_unit = _ON_UNIT_VER_RE.search(report_text)
    if m_unit:
        unit_shell = _normalize_reported_ver(m_unit.group(1))
        unit_launcher = _normalize_reported_ver(m_unit.group(2))

    code = result_code or ""
    if code.startswith("installed"):
        shell_v = card_shell or unit_shell
        launcher_v = card_launcher or unit_launcher
        status = "installed" if (shell_v or launcher_v) else "unknown"
    elif code.startswith("restored") or code.startswith("factory_already"):
        shell_v = None
        launcher_v = None
        status = "restored"
    elif code.startswith("already"):
        shell_v = unit_shell or card_shell
        launcher_v = unit_launcher or card_launcher
        status = "installed" if (shell_v or launcher_v) else "unknown"
    elif unit_shell is not None or unit_launcher is not None:
        shell_v = unit_shell
        launcher_v = unit_launcher
        status = "installed"
    elif m_unit is not None:
        shell_v = None
        launcher_v = None
        status = "not_installed"
    else:
        shell_v = None
        launcher_v = None
        status = "unknown"

    return CarReport(
        folder=newest_dir.relative_to(root).as_posix(),
        result_code=result_code,
        result_text=result_text,
        shell_version=shell_v,
        launcher_version=launcher_v,
        status=status,
    )


def is_map_card(root: Path) -> bool:
    """The car's map program is on the card, or OEM map content with an update manifest."""
    if (root / "Bin" / "AppNavi").is_file():
        return True
    has_xml = (root / ".lge.upgrade.xml").is_file() or (
        root / "g80apps" / ".installer" / "stash" / ".lge.upgrade.xml"
    ).is_file()
    return has_xml and any((root / marker).exists() for marker in _OEM_MARKERS)


# feature: card.recognize
def inspect(mount: Union[str, Path]) -> CardInfo:
    """Inspect a mounted card or USB stick and return a CardInfo summary.

    ``medium`` is ``"sd"`` for a recognized ``map_card`` and ``"usb"`` otherwise.
    A map card holds the car's map program (``Bin/AppNavi``), or OEM map content and a
    ``.lge.upgrade.xml``. The first test alone finds a card made by G80 Map Trimmer, which
    leaves out the update files. A blank SD card counts as ``usb``: on disk it cannot be
    distinguished from a USB stick.
    """
    root = Path(mount)
    if not root.is_dir():
        raise RecognizeError(f"mount folder does not exist: {mount}")

    state_info = g80card.card_state(root)
    card_st = str(state_info["state"])
    action = str(state_info["action"])
    apps = list(state_info["apps"])
    g80cp_off = bool(state_info["g80cp_off"])

    state_details = _parse_state_details(root / "g80apps" / ".installer" / "STATE")
    stash_map: Dict[str, str] = state_details["stash"]  # type: ignore[assignment]

    is_magic = os.path.lexists(root / "AppUpgrade.oem") or os.path.lexists(root / "g80mod" / "oem_stock")

    if is_magic:
        kind = "magic"
    elif is_map_card(root):
        kind = "map_card"
    elif (root / "g80apps").is_dir():
        kind = "apps_card"
    else:
        kind = "blank"

    medium = "sd" if kind == "map_card" else "usb"

    fw = "none" if is_magic else factory_update(root)
    own_xml = factory_manifest(root) if fw == "blocked" else _own_upgrade_xml_path(root, card_st, stash_map)
    card_sw_version = _read_xml_version(own_xml) if own_xml is not None else None

    car_report = _read_newest_car_report(root)
    usage = shutil.disk_usage(root)

    problems: List[str] = []
    if is_magic:
        problems.append("magic card (AppUpgrade.oem / g80mod/oem_stock): refused")
    if card_st == "disarming":
        problems.append("half-disarmed card (power cut during car disarm): needs a re-arm")
    if card_st in ("none", "disarmed", "") and _is_ours_app_upgrade(root / "AppUpgrade"):
        problems.append("root AppUpgrade is our installer without an armed STATE")
    if g80cp_off:
        problems.append("Apps disabled on this card (g80cp_off present)")
    ver_files = [
        f
        for f in os.listdir(root)
        if not f.startswith(".") and f.endswith(".ver") and (root / f).is_file()
    ]
    if len(ver_files) > 1:
        problems.append(f"multiple .ver files at card root ({len(ver_files)})")

    return CardInfo(
        mount=str(root),
        kind=kind,
        medium=medium,
        card_sw_version=card_sw_version,
        card_state=card_st,
        action=action,
        apps=apps,
        g80cp_off=g80cp_off,
        armed_shell_version=state_details["armed_shell"],  # type: ignore[arg-type]
        armed_launcher_version=state_details["armed_launcher"],  # type: ignore[arg-type]
        car_report=car_report,
        free_bytes=int(usage.free),
        total_bytes=int(usage.total),
        problems=problems,
        app_versions={aid: read_installed_version(root / "g80apps" / aid) for aid in apps},
        app_names={aid: n for aid in apps for n in [read_app_name(root / "g80apps" / aid)] if n},
        app_order=read_app_order(root),
        factory_update=fw,
    )
