"""Installation and restore planning rules (SPLIT_PLAN section 6)."""

from dataclasses import dataclass, field
from typing import Any, Dict, List, Optional, Sequence

from ._platform import g80card
from .recognize import CardInfo
from .texts import t


def non_map_media_warning(drive_kind_hint: Optional[str] = None) -> str:
    """Warning for a target without OEM map files, tailored to SD, USB, or unknown."""
    if drive_kind_hint == "sd":
        return t("card_sd_note")
    if drive_kind_hint == "usb":
        return t("card_usb_note")
    return t("card_other_media_note")


@dataclass(frozen=True)
class Plan:
    """Validated action plan ready for confirmation and apply()."""

    action: str  # "install" | "restore"
    packages: List[Dict[str, Any]]
    core: Optional[Dict[str, Any]]
    arm_action: Optional[str]  # "install" | "restore" | None
    warnings: List[str] = field(default_factory=list)
    blockers: List[str] = field(default_factory=list)
    summary_lines: List[str] = field(default_factory=list)
    keep_existing_apps: bool = False
    required_bytes: int = 0
    app_order: Optional[List[str]] = None
    # block the card's own factory update afterwards; None: leave it as it was (factory.py)
    block_factory: Optional[bool] = None


def _entry_write_bytes(entry: Dict[str, Any]) -> int:
    if "size_kb" in entry and isinstance(entry["size_kb"], int):
        return int(entry["size_kb"]) * 1024
    return int(entry.get("size", 0))


def _car_software_warning(card_sw: str, pkg: Dict[str, Any]) -> Optional[str]:
    cars = pkg.get("cars") or []
    if not cars or card_sw in cars:
        return None
    label = str(pkg.get("name") or pkg.get("id") or "This package")
    tested = ", ".join(str(c) for c in cars)
    return (
        f"Your car's software is {card_sw}; {label} was tested on {tested}. "
        "It will most likely work. The car checks every file before it changes anything."
    )


def _add_unique(items: List[str], text: str) -> None:
    if text not in items:
        items.append(text)


# feature: plan.version_gate, plan.space
def make_plan(
    card_info: CardInfo,
    selected_entries: Sequence[Dict[str, Any]],
    core_entry: Optional[Dict[str, Any]] = None,
    *,
    action: str = "install",
    drive_kind_hint: Optional[str] = None,
    app_order: Optional[Sequence[str]] = None,
    block_factory: Optional[bool] = None,
) -> Plan:
    """Build an install or restore plan from card inspection and selected entries."""
    if action not in ("install", "restore"):
        raise ValueError(f"unsupported plan action {action!r}")

    warnings: List[str] = []
    blockers: List[str] = []
    summary: List[str] = []

    if card_info.kind == "magic":
        _add_unique(
            blockers,
            "This is a magic card (AppUpgrade.oem / g80mod/oem_stock). Refused: one card, one job.",
        )

    for prob in card_info.problems:
        if "root AppUpgrade is our installer without an armed STATE" in prob:
            _add_unique(blockers, prob)
        elif "multiple .ver files" in prob:
            _add_unique(blockers, prob)

    selected_list = list(selected_entries)
    keep_existing_apps = action == "restore"

    if action == "restore":
        if core_entry is None:
            _add_unique(blockers, "Removing Apps from your car requires a core package (g80.core).")
        arm_action: Optional[str] = "restore"
        if card_info.card_state == "disarming":
            _add_unique(
                warnings,
                "Card was half-disarmed (power cut during car disarm) and will be re-armed for restore.",
            )
        if card_info.apps:
            summary.append(
                f"Arm card to restore factory SiriusXM Data (keeping existing apps: {', '.join(card_info.apps)})."
            )
        else:
            summary.append("Arm card to restore factory SiriusXM Data.")
        packages_to_write: List[Dict[str, Any]] = []
    else:
        packages_to_write = selected_list
        # Determine whether the card needs arming for core install/update.
        car_launcher = (
            card_info.car_report.launcher_version
            if card_info.car_report is not None
            else None
        )
        car_shell = (
            card_info.car_report.shell_version
            if card_info.car_report is not None
            else None
        )
        car_status = (
            card_info.car_report.status
            if card_info.car_report is not None
            else "unknown"
        )

        needs_core = False
        if card_info.card_state == "disarming":
            needs_core = True
            _add_unique(
                warnings,
                "Card was half-disarmed (power cut during car disarm) and will be re-armed.",
            )
        elif car_status in ("unknown", "not_installed", "restored") or car_launcher is None:
            needs_core = True
        elif core_entry is not None:
            core_ver = str(core_entry["version"])
            if g80card.parse_semver(car_launcher) < g80card.parse_semver(core_ver):
                needs_core = True
            else:
                core_shell = core_entry.get("shell")
                if (
                    isinstance(core_shell, str)
                    and core_shell
                    and car_shell is not None
                    and g80card.parse_semver(car_shell) < g80card.parse_semver(core_shell)
                ):
                    needs_core = True

        if core_entry is None:
            if card_info.card_state == "disarming":
                _add_unique(
                    blockers,
                    "Card is half-disarmed and needs a re-arm, which requires a core package.",
                )
            elif needs_core:
                _add_unique(
                    warnings,
                    "Car launcher state is unknown or not installed and no core package was supplied; "
                    "only apps will be written.",
                )
            arm_action = None
            effective_core_ver: Optional[str] = car_launcher
        else:
            core_ver = str(core_entry["version"])
            core_shell = core_entry.get("shell")
            already_armed_with_core = (
                card_info.card_state == "armed"
                and card_info.action == "install"
                and card_info.armed_launcher_version == core_ver
                and (
                    not isinstance(core_shell, str)
                    or not core_shell
                    or card_info.armed_shell_version == core_shell
                )
            )
            if needs_core and not already_armed_with_core:
                arm_action = "install"
            else:
                arm_action = None

            if needs_core:
                effective_core_ver = core_ver
            elif car_launcher is not None and g80card.parse_semver(car_launcher) >= g80card.parse_semver(core_ver):
                effective_core_ver = car_launcher
            else:
                effective_core_ver = core_ver

        # Check each selected package: media, requires.core, cars.
        seen_ids = set()
        for pkg in selected_list:
            pid = str(pkg.get("id") or "")
            if pid in seen_ids:
                _add_unique(blockers, f"Duplicate package selected: {pid}")
                continue
            seen_ids.add(pid)

            media = pkg.get("media") or ["sd", "usb"]
            if card_info.medium not in media:
                if "sd" in media and card_info.medium == "usb":
                    _add_unique(warnings, non_map_media_warning(drive_kind_hint))
                else:
                    _add_unique(
                        blockers,
                        f"Package {pid} is not supported on medium {card_info.medium!r}.",
                    )

            req = pkg.get("requires") or {}
            req_core = req.get("core") if isinstance(req, dict) else None
            if isinstance(req_core, str) and req_core.startswith(">="):
                min_core = req_core[2:]
                if effective_core_ver is None:
                    _add_unique(
                        blockers,
                        f"Package {pid} requires core {req_core}, but no core version is available.",
                    )
                elif g80card.parse_semver(effective_core_ver) < g80card.parse_semver(min_core):
                    _add_unique(
                        blockers,
                        f"Package {pid} requires core {req_core}, but the car will have {effective_core_ver}.",
                    )

            if card_info.card_sw_version:
                warn = _car_software_warning(card_info.card_sw_version, pkg)
                if warn:
                    _add_unique(warnings, warn)

        if arm_action is not None and core_entry is not None and card_info.card_sw_version:
            warn = _car_software_warning(card_info.card_sw_version, core_entry)
            if warn:
                _add_unique(warnings, warn)

        # Unselected apps are NOT kept: g80card replaces g80apps/ as a whole.
        removed_apps = [aid for aid in card_info.apps if aid not in seen_ids]
        selected_desc = ", ".join(str(p["id"]) for p in selected_list) or "(none)"
        summary.append(
            f"Apps on card ({card_info.medium}): {selected_desc}. "
            "g80apps/ is replaced as a whole (only selected apps are kept; Documents/ is untouched)."
        )
        if removed_apps:
            summary.append(
                f"Existing unselected apps that will be removed: {', '.join(removed_apps)}."
            )
        if arm_action == "install" and core_entry is not None:
            summary.append(
                f"Card will be armed (install) with g80.core {core_entry['version']} — "
                "press Settings > Update in the car."
            )
        elif card_info.card_state == "armed" and card_info.action == "install":
            summary.append(
                "Card is already armed with this core — existing installer payload is kept."
            )
        else:
            summary.append(
                "Core is already up to date on the car — card will not be armed (apps ready immediately)."
            )

    # Free space check: staged bytes + max(min_free_mb).
    total_write_bytes = sum(_entry_write_bytes(p) for p in packages_to_write)
    if arm_action is not None and core_entry is not None:
        total_write_bytes += _entry_write_bytes(core_entry)

    max_min_free_mb = 0
    for p in packages_to_write:
        mf = int(p.get("min_free_mb", 0) or 0)
        if mf > max_min_free_mb:
            max_min_free_mb = mf
    if arm_action is not None and core_entry is not None:
        mf = int(core_entry.get("min_free_mb", 0) or 0)
        if mf > max_min_free_mb:
            max_min_free_mb = mf

    required_bytes = total_write_bytes + (max_min_free_mb * 1024 * 1024)
    if card_info.free_bytes < required_bytes:
        need_mb = required_bytes / (1024 * 1024)
        free_mb = card_info.free_bytes / (1024 * 1024)
        _add_unique(
            blockers,
            f"Not enough free space on card: need {need_mb:.1f} MB "
            f"(packages + {max_min_free_mb} MB required free), only {free_mb:.1f} MB free.",
        )

    return Plan(
        action=action,
        packages=packages_to_write,
        core=core_entry,
        arm_action=arm_action,
        warnings=warnings,
        blockers=blockers,
        summary_lines=summary,
        keep_existing_apps=keep_existing_apps,
        required_bytes=required_bytes,
        app_order=list(app_order) if app_order else None,
        block_factory=block_factory,
    )
