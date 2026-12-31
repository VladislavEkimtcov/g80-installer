"""Headless screen state machine and worker orchestration for G80 Apps GUI.

This module intentionally has zero ``tkinter`` imports so tests can drive all
screens, polling, threading, error mapping, backups, and sources headlessly.
"""

from dataclasses import dataclass, field
from datetime import date
import hashlib
import os
from pathlib import Path
import queue
import shutil
import stat
import threading
from typing import Any, Callable, Dict, List, Optional, Sequence, Set, Tuple, Union
import zipfile

from ._platform import g80card, get_config_dir
from .apply import ApplyError, ApplyReport, _write_log, apply, get_log_path
from .download import DownloadError, get as download_get
from .drives import Drive, DriveError, eject, list_drives
from .plan import Plan, make_plan, non_map_media_warning
from .recognize import CardInfo, RecognizeError, inspect
from .sources import (
    DEFAULT_SOURCE_URL,
    ListedSource,
    Source,
    SourceError,
    _discover_pubkey,
    _local_dir_from_source,
    add_source,
    fetch,
    fetch_listed,
    fetch_local_folder,
    is_default_source,
    list_sources,
    normalize_source_url,
    package_owners,
    remove_source,
    source_key,
)
from .texts import t


STATES = (
    "welcome",
    "insert",
    "card",
    "backup",
    "sources",
    "preparing",
    "done",
    "error",
)


def format_bytes(num_bytes: int) -> str:
    """Format byte count into plain MB/GB/KB strings."""
    if num_bytes >= 1024 * 1024 * 1024:
        return f"{num_bytes / (1024 * 1024 * 1024):.1f} GB"
    if num_bytes >= 1024 * 1024:
        return f"{num_bytes / (1024 * 1024):.1f} MB"
    if num_bytes >= 1024:
        return f"{num_bytes / 1024:.1f} KB"
    return f"{num_bytes} B"


def list_fake_drives(folder: Union[str, Path]) -> List[Drive]:
    """Treat every direct subfolder of ``folder`` as a removable drive."""
    root = Path(folder).expanduser()
    if not root.is_dir():
        return []
    drives: List[Drive] = []
    for entry in sorted(root.iterdir(), key=lambda p: p.name.lower()):
        if entry.name.startswith(".") or not entry.is_dir():
            continue
        try:
            usage = shutil.disk_usage(entry)
            total_b, free_b = int(usage.total), int(usage.free)
        except OSError:
            total_b, free_b = 0, 0
        has_xml = (entry / ".lge.upgrade.xml").is_file() or (
            entry / "g80apps" / ".installer" / "stash" / ".lge.upgrade.xml"
        ).is_file()
        kind_hint = "sd" if has_xml else "usb"
        drives.append(
            Drive(
                mount=str(entry),
                label=entry.name,
                fs="FAT32",
                size_bytes=total_b,
                free_bytes=free_b,
                device=f"fake://{entry.name}",
                kind_hint=kind_hint,
            )
        )
    return drives


def make_fake_eject(
    config_dir: Optional[Union[str, Path]] = None,
    log_sink: Optional[List[str]] = None,
) -> Callable[[Union[Drive, str, Path]], None]:
    """Return a no-op eject function that logs instead of calling OS eject."""

    def _fake_eject(drive: Union[Drive, str, Path]) -> None:
        mount = drive.mount if isinstance(drive, Drive) else str(drive)
        msg = f"fake_eject mount={mount}"
        if log_sink is not None:
            log_sink.append(msg)
        try:
            _write_log(msg, config_dir=config_dir)
        except OSError:
            pass

    return _fake_eject


@dataclass(frozen=True)
class FlowEvent:
    """Event emitted by Flow for the GUI (or tests) to consume."""

    kind: str
    data: Dict[str, Any] = field(default_factory=dict)


@dataclass(frozen=True)
class AppOption:
    """An app offered on the Card screen."""

    id: str
    name: str
    version: str
    size_bytes: int
    description: str
    entry: Dict[str, Any]
    allowed: bool
    reason: Optional[str]
    selected_by_default: bool
    installed_version: Optional[str] = None  # on the card now (None: not there, or not known)
    source_name: Optional[str] = None  # the added source it comes from; None: the default source

    @property
    def is_update(self) -> bool:
        """On the card in an older version than the one offered."""
        if not self.allowed or not self.installed_version:
            return False
        return g80card.parse_semver(self.installed_version) < g80card.parse_semver(self.version)


@dataclass(frozen=True)
class SourcePreview:
    """Candidate source awaiting user trust confirmation."""

    url: str
    name: str
    key_id: str
    pubkey_text: str
    trust_warning: str


def _entry_display_size(entry: Dict[str, Any]) -> int:
    if isinstance(entry.get("size_kb"), int):
        return int(entry["size_kb"]) * 1024
    return int(entry.get("size", 0) or 0)


# feature: flow.errors
def _map_exception_message(exc: Exception, *, pkg_name: str = "") -> str:
    """Translate internal errors into plain language without jargon."""
    msg = str(exc)
    low = msg.lower()
    if isinstance(exc, SourceError):
        if "newer installer" in low or "format" in low:
            return t("err_source_newer")
        if "no public key" in low:
            return t("err_source_nokey")
        if "verification failed" in low or "invalid public key" in low or "key" in low:
            return t("err_source_verify")
        return t("err_source_fetch")
    if isinstance(exc, DownloadError):
        return t("err_download", name=pkg_name or "the app")
    if isinstance(exc, ApplyError):
        if "verification failed" in low:
            return t("err_verify")
        return t("err_write")
    if isinstance(exc, DriveError):
        return t("err_drive")
    if isinstance(exc, (RecognizeError, g80card.CardError, g80card.PackageError)):
        return t("err_generic")
    return t("err_generic")


# feature: card.app_order
def sort_app_order(
    items: Sequence[Tuple[str, str]],
    order_ids: Sequence[str] = (),
) -> List[str]:
    """Order (app_id, name) pairs by explicit order_ids first, then alphabetically by name (case-insensitive)."""
    rank: Dict[str, int] = {}
    for aid in order_ids:
        if aid not in rank:
            rank[aid] = len(rank)
    fallback = len(rank)
    return [
        aid
        for aid, _name in sorted(
            items,
            key=lambda pair: (rank.get(pair[0], fallback), pair[1].lower(), pair[1], pair[0]),
        )
    ]


# feature: card.update_offer
def update_lines(info: CardInfo, core: Optional[Dict[str, Any]], options: Sequence[AppOption]) -> List[str]:
    """What has a newer version here than on this card or in the car (spec/cases/update_offer.json).

    The system: the car's launcher (its newest report) or, with no report, the launcher this card is armed
    with, older than the newest core; not when the card already carries that core for the car. Apps: the
    version recorded on the card (g80apps/<id>/.package.json) older than the one offered.
    """
    lines: List[str] = []
    if core is not None:
        cr = info.car_report
        have = cr.launcher_version if cr is not None and cr.status == "installed" else None
        if have is None and info.card_state == "armed" and info.action == "install":
            have = info.armed_launcher_version
        try:
            core_v = g80card.parse_semver(str(core["version"]))
            newer = have is not None and g80card.parse_semver(have) < core_v
            armed = info.armed_launcher_version
            if (newer and info.card_state == "armed" and info.action == "install" and armed
                    and g80card.parse_semver(armed) >= core_v):
                newer = False  # already on this card, waiting for the car to run it
        except g80card.PackageError:
            newer = False
        if newer:
            lines.append(t("card_update_line", name=t("card_update_system_name"), old=have, new=str(core["version"])))
    for opt in options:
        if opt.is_update:
            lines.append(t("card_update_line", name=opt.name, old=opt.installed_version, new=opt.version))
    return lines


class Flow:
    """Headless screen state machine and worker coordinator."""

    def __init__(
        self,
        *,
        config_dir: Optional[Union[str, Path]] = None,
        list_drives_fn: Optional[Callable[[], List[Drive]]] = None,
        eject_fn: Optional[Callable[[Union[Drive, str, Path]], None]] = None,
        opener: Optional[Callable[..., Any]] = None,
        override_source: Optional[Union[str, Path]] = None,
        today_fn: Optional[Callable[[], str]] = None,
    ) -> None:
        self.config_dir = Path(config_dir) if config_dir is not None else get_config_dir()
        self._list_drives_fn = list_drives_fn or list_drives
        self._eject_fn = eject_fn or eject
        self._opener = opener
        self._override_source = str(override_source) if override_source is not None else None
        self._today_fn = today_fn or (lambda: date.today().isoformat())

        self.events: "queue.Queue[FlowEvent]" = queue.Queue()
        self._lock = threading.RLock()
        self._worker: Optional[threading.Thread] = None
        self._polling_worker: Optional[threading.Thread] = None

        # Public state read by GUI / tests
        self.state: str = "welcome"
        self.drives: List[Drive] = []
        self.selected_drive: Optional[Drive] = None
        self.card_info: Optional[CardInfo] = None
        self.loading_card: bool = False
        self._auto_select_single: bool = True

        # Catalog & selection on card screen
        self.core_entry: Optional[Dict[str, Any]] = None
        self.app_options: List[AppOption] = []
        self.selected_app_ids: Set[str] = set()
        self.custom_app_order: bool = False
        self._draft_order_ids: Optional[List[str]] = None
        self._order_explicit: bool = False
        self.plan: Optional[Plan] = None
        self._pkg_local_dirs: Dict[Tuple[str, str], Optional[Path]] = {}

        # Preparing & done state
        self.eject_after_install: bool = True
        self.block_factory_update: bool = True
        self.preparing_action: str = "install"  # "install" | "restore"
        self.progress_fraction: float = 0.0
        self.progress_text: str = ""
        self.apply_report: Optional[ApplyReport] = None
        self.done_message: str = ""
        self.eject_warning: Optional[str] = None

        # Backup state
        self.backup_in_progress: bool = False
        self.backup_done: bool = False
        self.backup_path: Optional[str] = None
        self.backup_count: int = 0
        self.backup_error: Optional[str] = None
        self.backup_progress_text: str = ""
        self.backup_progress_fraction: float = 0.0

        # Sources state
        self.sources_list: List[Source] = list_sources(self.config_dir)
        self.pending_source: Optional[SourcePreview] = None
        self.source_checking: bool = False
        self.source_error: Optional[str] = None
        self.source_status: Optional[str] = None
        self.listed_sources: Optional[List[ListedSource]] = None  # None: not loaded (yet)
        self.listed_loading: bool = False
        self.source_from_list: bool = False  # the check on screen was started from that list, not by address
        self._app_sources: Dict[str, str] = {}  # app id -> name of the added source it comes from
        self.failed_sources: List[str] = []  # added sources that did not load, by name
        self._return_from_sources: str = "welcome"
        self._sources_dirty: bool = False

        # Error / refusal state
        self.error_title: str = ""
        self.error_message: str = ""
        self.can_save_report: bool = True
        self._error_back_state: str = "insert"

    def is_busy(self) -> bool:
        """Return True while a non-interruptible card write or backup is running."""
        with self._lock:
            if self.state == "preparing":
                return True
            if self.state == "backup" and self.backup_in_progress:
                return True
            return False

    def _emit(self, kind: str, **data: Any) -> None:
        self.events.put(FlowEvent(kind=kind, data=data))

    def drain_events(self) -> List[FlowEvent]:
        """Drain and return all currently queued events."""
        out: List[FlowEvent] = []
        while True:
            try:
                out.append(self.events.get_nowait())
            except queue.Empty:
                break
        return out

    def wait_idle(self, timeout: float = 15.0) -> List[FlowEvent]:
        """Wait for any running background worker to finish and return drained events."""
        for attr in ("_worker", "_polling_worker"):
            w = getattr(self, attr, None)
            if w is not None and w.is_alive():
                w.join(timeout=timeout)
        return self.drain_events()

    def _run_task(self, fn: Callable[[], None], *, background: bool) -> None:
        if not background:
            fn()
            return
        t_obj = threading.Thread(target=lambda: self._guarded(fn), daemon=True)
        with self._lock:
            self._worker = t_obj
        t_obj.start()

    # feature: flow.fail_safe
    def _guarded(self, fn: Callable[[], None]) -> None:
        """A background step that fails in a way nobody planned for ends on the error screen, logged: never
        stuck on "Preparing" (a busy screen the window will not close over) and never a silent dead thread."""
        try:
            fn()
        except Exception as exc:  # noqa: BLE001 - the last line of defence
            self._log(f"unexpected_error state={self.state} error={exc!r}")
            with self._lock:
                self.backup_in_progress = False
            back = "card" if self.card_info is not None else "insert"
            self._enter_error(
                t("err_title"),
                t("err_generic"),
                back_state=back,
                selected_drive=self.selected_drive,
                card_info=self.card_info,
            )

    def _card_still_the_same(self, plan_to_run: Plan, info: CardInfo, core_entry: Optional[Dict[str, Any]]) -> bool:
        """Right before the first write: the card in the slot is still the one the plan was made for, and the
        plan still holds (the card can be swapped, pulled or filled while the packages download)."""
        try:
            now = inspect(info.mount)
        except Exception as exc:  # noqa: BLE001 - gone or unreadable is "not the same"
            self._log(f"card_recheck_failed mount={info.mount} error={exc}")
            return False
        same = (now.kind, now.medium, now.card_state, now.action, sorted(now.apps), now.card_sw_version,
                now.factory_update) == (
            info.kind, info.medium, info.card_state, info.action, sorted(info.apps), info.card_sw_version,
            info.factory_update)
        again = make_plan(
            now,
            plan_to_run.packages,
            core_entry,
            action=plan_to_run.action,
            drive_kind_hint=self.selected_drive.kind_hint if self.selected_drive is not None else None,
        )
        if not same or again.blockers or again.arm_action != plan_to_run.arm_action:
            self._log(f"card_changed mount={info.mount} same={same} blockers={again.blockers} "
                      f"arm={again.arm_action} planned_arm={plan_to_run.arm_action}")
            return False
        return True

    def _log(self, msg: str) -> None:
        try:
            _write_log(msg, config_dir=self.config_dir)
        except OSError:
            pass

    # --- Navigation ---

    def next_from_welcome(self, *, auto_poll: bool = True, background: bool = True) -> None:
        with self._lock:
            self.state = "insert"
            self.selected_drive = None
            self.card_info = None
            self.loading_card = False
            self._auto_select_single = True
        self._emit("state_changed", state="insert")
        if auto_poll:
            self.poll_drives(background=background)

    def start_over(self) -> None:
        if self.is_busy():
            return
        with self._lock:
            self.state = "welcome"
            self.selected_drive = None
            self.card_info = None
            self.app_options = []
            self.selected_app_ids = set()
            self.custom_app_order = False
            self._draft_order_ids = None
            self._order_explicit = False
            self.plan = None
            self.apply_report = None
            self.done_message = ""
            self.eject_warning = None
            self.error_title = ""
            self.error_message = ""
        self._emit("state_changed", state="welcome")

    def back(self) -> None:
        if self.is_busy():
            return
        cur = self.state
        if cur == "insert":
            with self._lock:
                self.state = "welcome"
            self._emit("state_changed", state="welcome")
        elif cur == "card":
            with self._lock:
                self.state = "insert"
                self.selected_drive = None
                self.card_info = None
                self._auto_select_single = False
            self._emit("state_changed", state="insert")
            self.poll_drives(background=False)
        elif cur == "backup":
            with self._lock:
                self.state = "card"
                self.backup_error = None
            self._emit("state_changed", state="card")
        elif cur == "sources":
            self.back_from_sources()
        elif cur == "error":
            target = self._error_back_state
            if target == "card" and self.card_info is not None:
                with self._lock:
                    self.state = "card"
                self._emit("state_changed", state="card")
            elif target == "insert":
                with self._lock:
                    self.state = "insert"
                    self.selected_drive = None
                    self.card_info = None
                    self._auto_select_single = False
                self._emit("state_changed", state="insert")
            else:
                self.start_over()
        elif cur == "done":
            self.start_over()

    # --- Drive polling & card inspection ---

    # feature: flow.insert_poll
    def poll_drives(self, *, background: bool = True) -> None:
        if self.state != "insert" or self.loading_card:
            return
        if background:
            with self._lock:
                if self._polling_worker is not None and self._polling_worker.is_alive():
                    return
                t_obj = threading.Thread(target=self._do_poll_drives, daemon=True)
                self._polling_worker = t_obj
            t_obj.start()
        else:
            self._do_poll_drives()

    def _do_poll_drives(self) -> None:
        try:
            found = list(self._list_drives_fn())
        except Exception as exc:
            self._log(f"list_drives_failed error={exc}")
            found = []
        with self._lock:
            if self.state != "insert" or self.loading_card:
                return
            self.drives = found
            should_auto = self._auto_select_single and len(found) == 1
        if should_auto:
            self._inspect_and_load_card(found[0])
        else:
            self._emit("drives_updated", drives=found)

    def select_drive(self, drive: Drive, *, background: bool = True) -> None:
        with self._lock:
            self.loading_card = True
            self.selected_drive = drive
        self._emit("drives_updated", drives=self.drives, loading=True)
        self._run_task(lambda: self._inspect_and_load_card(drive), background=background)

    def _load_catalog(self) -> Tuple[Optional[Dict[str, Any]], List[Dict[str, Any]]]:
        """Fetch and merge verified packages from configured source(s)."""
        self._pkg_local_dirs.clear()
        indexes: List[Tuple[Dict[str, Any], Optional[Path]]] = []
        added_names: List[Optional[str]] = []  # beside indexes: the name of an added source, else None
        failed: List[str] = []

        if self._override_source is not None:
            norm = normalize_source_url(self._override_source)
            local_dir = _local_dir_from_source(norm)
            if local_dir is not None and local_dir.is_dir():
                idx, ldir = fetch_local_folder(local_dir)
                indexes.append((idx, ldir))
            else:
                idx = fetch(
                    norm,
                    config_dir=self.config_dir,
                    allow_tofu=True,
                    pin_on_tofu=False,
                    opener=self._opener,
                )
                indexes.append((idx, None))
        else:
            configured = list_sources(self.config_dir)
            has_custom = any(not s.is_default for s in configured)
            for src in configured:
                if src.is_default and src.pubkey_text is None and has_custom:
                    continue
                try:
                    idx = fetch(src, config_dir=self.config_dir, opener=self._opener)
                except SourceError as exc:
                    # feature: sources.skip_failed
                    if src.is_default or not indexes:
                        raise
                    self._log(f"added_source_failed url={src.url} error={exc}")
                    failed.append(src.name)
                    continue
                local_dir = _local_dir_from_source(normalize_source_url(src.url))
                indexes.append((idx, local_dir))
                added_names.append(None if src.is_default else src.name)

        core_entry: Optional[Dict[str, Any]] = None
        all_apps: List[Dict[str, Any]] = []
        owners = package_owners([idx for idx, _ in indexes])
        with self._lock:
            self.failed_sources = failed
            self._app_sources = {
                pid: str(added_names[pos])
                for pid, pos in owners.items()
                if pos < len(added_names) and added_names[pos] is not None
            }
        for pos, (idx, ldir) in enumerate(indexes):
            for pkg in idx.get("packages", []):
                if owners[str(pkg.get("id"))] != pos:
                    continue
                key = (str(pkg.get("id")), str(pkg.get("version")))
                self._pkg_local_dirs[key] = ldir
                if pkg.get("type") == "system" and pkg.get("id") == "g80.core":
                    if core_entry is None or g80card.parse_semver(
                        str(pkg["version"])
                    ) > g80card.parse_semver(str(core_entry["version"])):
                        core_entry = pkg
                elif pkg.get("type") == "app":
                    all_apps.append(pkg)

        return core_entry, all_apps

    # feature: card.app_list, card.app_order
    def _build_app_options(
        self,
        card_info: CardInfo,
        core_entry: Optional[Dict[str, Any]],
        all_apps: List[Dict[str, Any]],
        *,
        drive_kind_hint: Optional[str] = None,
        order_ids: Sequence[str] = (),
    ) -> List[AppOption]:
        if core_entry is not None:
            effective_core = str(core_entry["version"])
        elif card_info.car_report and card_info.car_report.launcher_version:
            effective_core = card_info.car_report.launcher_version
        else:
            effective_core = None

        by_id: Dict[str, List[Dict[str, Any]]] = {}
        for pkg in all_apps:
            by_id.setdefault(str(pkg["id"]), []).append(pkg)

        options: List[AppOption] = []

        for pid in sorted(by_id.keys()):
            entries = sorted(
                by_id[pid],
                key=lambda p: g80card.parse_semver(str(p["version"])),
                reverse=True,
            )
            chosen: Optional[Dict[str, Any]] = None
            core_reason: Optional[str] = None

            if effective_core is not None:
                eff_tuple = g80card.parse_semver(effective_core)
                for cand in entries:
                    req = (cand.get("requires") or {}).get("core")
                    if isinstance(req, str) and req.startswith(">="):
                        if eff_tuple < g80card.parse_semver(req[2:]):
                            continue
                    chosen = cand
                    break

            if chosen is None:
                chosen = entries[0]
                req = (chosen.get("requires") or {}).get("core")
                if isinstance(req, str) and req.startswith(">="):
                    core_reason = t("card_app_reason_core", req=req[2:])
                else:
                    core_reason = t("card_app_reason_core", req="latest")

            media = chosen.get("media") or ["sd", "usb"]
            allowed = True
            reason: Optional[str] = None
            if core_reason is not None:
                allowed = False
                reason = core_reason

            default_tick = bool(
                allowed
                and (
                    pid in card_info.apps
                    or (
                        pid == "carplay"
                        and (card_info.medium in media or drive_kind_hint == "sd")
                    )
                )
            )
            options.append(
                AppOption(
                    id=pid,
                    name=str(chosen.get("name") or pid),
                    version=str(chosen["version"]),
                    size_bytes=_entry_display_size(chosen),
                    description=str(chosen.get("description") or ""),
                    entry=chosen,
                    allowed=allowed,
                    reason=reason,
                    selected_by_default=default_tick,
                    installed_version=card_info.app_versions.get(pid),
                    source_name=self._app_sources.get(pid),
                )
            )
        ordered = sort_app_order([(o.id, o.name) for o in options], order_ids)
        by_opt = {o.id: o for o in options}
        return [by_opt[pid] for pid in ordered]

    def _inspect_and_load_card(self, drive: Drive) -> None:
        try:
            info = inspect(drive.mount)
        except (RecognizeError, g80card.CardError, OSError) as exc:
            self._log(f"inspect_failed mount={drive.mount} error={exc}")
            self._enter_error(
                t("err_title"),
                _map_exception_message(exc),
                back_state="insert",
            )
            return

        if info.kind == "magic":
            self._log(f"refused_magic_card mount={drive.mount}")
            self._enter_error(
                t("refusal_magic_title"),
                t("refusal_magic_body"),
                back_state="insert",
                selected_drive=drive,
                card_info=info,
            )
            return

        for prob in info.problems:
            if (
                "root AppUpgrade is our installer without an armed STATE" in prob
                or "multiple .ver files" in prob
            ):
                self._log(f"refused_card_problem mount={drive.mount} problem={prob}")
                self._enter_error(
                    t("refusal_card_title"),
                    t("refusal_card_body"),
                    back_state="insert",
                    selected_drive=drive,
                    card_info=info,
                )
                return

        try:
            core_entry, all_apps = self._load_catalog()
        except Exception as exc:
            self._log(f"catalog_load_failed error={exc}")
            self._enter_error(
                t("err_title"),
                _map_exception_message(exc),
                back_state="insert",
                selected_drive=drive,
                card_info=info,
            )
            return

        with self._lock:
            draft = self._draft_order_ids
            self._draft_order_ids = None
        if draft is not None:
            order_ids = draft
            has_custom = bool(draft)
        else:
            order_ids = info.app_order
            has_custom = bool(info.app_order)
        options = self._build_app_options(
            info, core_entry, all_apps, drive_kind_hint=drive.kind_hint, order_ids=order_ids
        )
        default_selected = {opt.id for opt in options if opt.selected_by_default}

        with self._lock:
            self.selected_drive = drive
            self.card_info = info
            self.core_entry = core_entry
            self.app_options = options
            self.selected_app_ids = default_selected
            self.custom_app_order = has_custom
            self._order_explicit = draft is not None
            self.loading_card = False
            self.backup_done = False
            self.backup_path = None
            self.backup_error = None
            self._recompute_plan_locked()
            self.state = "card"
        self._emit("state_changed", state="card")

    def _recompute_plan_locked(self) -> None:
        if self.card_info is None:
            self.plan = None
            return
        selected_entries = [
            opt.entry for opt in self.app_options if opt.id in self.selected_app_ids
        ]
        order = (
            [opt.id for opt in self.app_options if opt.id in self.selected_app_ids]
            if self.custom_app_order
            else None
        )
        self.plan = make_plan(
            self.card_info,
            selected_entries,
            self.core_entry,
            action="install",
            drive_kind_hint=self.selected_drive.kind_hint if self.selected_drive is not None else None,
            app_order=order,
            block_factory=self._block_choice(self.card_info),
        )

    # feature: card.app_order
    def move_app(self, app_id: str, to_index: int) -> bool:
        """Move ``app_id`` to ``to_index`` in the launcher display order."""
        with self._lock:
            idx = next((i for i, o in enumerate(self.app_options) if o.id == app_id), -1)
            if idx < 0:
                return False
            target = max(0, min(len(self.app_options) - 1, int(to_index)))
            if target == idx:
                return False
            item = self.app_options.pop(idx)
            self.app_options.insert(target, item)
            self.custom_app_order = True
            self._order_explicit = True
            self._recompute_plan_locked()
        self._emit("state_changed", state="card")
        return True

    # feature: card.app_order
    def reset_app_order(self) -> bool:
        """Clear any custom order preference and sort apps alphabetically."""
        with self._lock:
            ordered = sort_app_order([(o.id, o.name) for o in self.app_options], ())
            by_opt = {o.id: o for o in self.app_options}
            new_opts = [by_opt[pid] for pid in ordered]
            changed = self.custom_app_order or [o.id for o in new_opts] != [o.id for o in self.app_options]
            self.app_options = new_opts
            self.custom_app_order = False
            self._order_explicit = True
            self._recompute_plan_locked()
        if changed:
            self._emit("state_changed", state="card")
        return changed

    def toggle_app(self, app_id: str, selected: bool) -> None:
        with self._lock:
            opt = next((o for o in self.app_options if o.id == app_id), None)
            if opt is None or (selected and not opt.allowed):
                return
            if selected:
                self.selected_app_ids.add(app_id)
            else:
                self.selected_app_ids.discard(app_id)
            self._recompute_plan_locked()
        self._emit("state_changed", state="card")

    def set_selected_apps(self, app_ids: Sequence[str]) -> None:
        with self._lock:
            allowed_ids = {o.id for o in self.app_options if o.allowed}
            self.selected_app_ids = {aid for aid in app_ids if aid in allowed_ids}
            self._recompute_plan_locked()
        self._emit("state_changed", state="card")

    # --- Plain-language presentation helpers for Card screen ---

    # feature: card.summary
    def card_summary(self) -> Dict[str, Any]:
        """Return plain-language fields for the Card screen."""
        info = self.card_info
        if info is None:
            return {}

        kind_hint = self.selected_drive.kind_hint if self.selected_drive is not None else None
        if info.kind == "map_card":
            title = t("card_title_map")
        elif info.kind == "apps_card":
            if kind_hint == "sd":
                title = t("card_title_apps_sd")
            elif kind_hint == "usb":
                title = t("card_title_apps_usb")
            else:
                title = t("card_title_apps_other")
        else:
            title = t("card_title_blank_sd") if kind_hint == "sd" else t("card_title_blank")

        sw_line = (
            t("card_sw_line", sw=info.card_sw_version)
            if info.card_sw_version
            else t("card_sw_unknown")
        )

        cr = info.car_report
        if cr is not None and cr.status == "installed":
            ver = cr.launcher_version or cr.shell_version or ""
            car_line = t("card_car_installed", ver=ver)
        elif cr is not None and cr.status == "restored":
            car_line = t("card_car_restored")
        else:
            car_line = t("card_car_none")

        if info.apps:
            name_map = self._app_names()
            pretty = ", ".join(name_map.get(aid, aid) for aid in info.apps)
            on_card_line = t("card_on_card_apps", apps=pretty)
        else:
            on_card_line = t("card_on_card_none")

        notes: List[str] = []
        if info.medium == "usb":
            notes.append(non_map_media_warning(kind_hint))
        if info.card_state == "disarming":
            notes.append(t("card_interrupted_note"))
        if (
            info.kind == "map_card"
            and not info.apps
            and cr is not None
            and cr.status == "installed"
        ):
            notes.append(t("card_reinstall_note"))
        for name in self.failed_sources:
            notes.append(t("card_source_failed", name=name))

        sw_warning = self._software_warning_text()
        if sw_warning:
            notes.append(sw_warning)

        need_bytes = self.plan.required_bytes if self.plan is not None else 0
        space_line = t(
            "card_space_line",
            need=format_bytes(need_bytes),
            free=format_bytes(info.free_bytes),
        )

        blocker_text: Optional[str] = None
        if not self.app_options:
            blocker_text = t("card_no_apps_available")
        elif not self.selected_app_ids:
            blocker_text = t("card_select_one")
        elif self.plan is not None and self.plan.blockers:
            joined = " ".join(self.plan.blockers).lower()
            if "free space" in joined:
                blocker_text = t("card_space_low")
            else:
                blocker_text = t("refusal_card_body")

        can_continue = bool(
            self.selected_app_ids and self.plan is not None and not self.plan.blockers
        )
        updates = self.available_updates()
        return {
            "title": title,
            "sw_line": sw_line,
            "car_line": car_line,
            "on_card_line": on_card_line,
            "notes": notes,
            "space_line": space_line,
            "blocker_text": blocker_text,
            "can_continue": can_continue,
            "can_remove": self.core_entry is not None and info.kind != "magic",
            "updates": updates,
            "primary_text": t("btn_update_card") if updates else t("btn_continue"),
            "custom_order": self.custom_app_order,
            # None: the card has no factory update, so there is nothing to choose
            "block_factory": self._block_choice(info),
            "block_factory_note": t(
                "card_block_factory_on" if self.block_factory_update else "card_block_factory_off"
            ),
        }

    def available_updates(self) -> List[str]:
        """'Name: 1.0.0 -> 1.0.1' lines for what on this card (or in the car) has a newer version here."""
        if self.card_info is None:
            return []
        return update_lines(self.card_info, self.core_entry, self.app_options)

    def _app_names(self) -> Dict[str, str]:
        """Display names: the sources' names, else the card's own app.json names, else the id."""
        names: Dict[str, str] = dict(self.card_info.app_names) if self.card_info is not None else {}
        names.update({o.id: o.name for o in self.app_options})
        return names

    def _software_warning_text(self) -> Optional[str]:
        info = self.card_info
        if info is None or not info.card_sw_version:
            return None
        sw = info.card_sw_version
        pkgs: List[Dict[str, Any]] = [
            o.entry for o in self.app_options if o.id in self.selected_app_ids
        ]
        if self.plan is not None and self.plan.arm_action is not None and self.core_entry is not None:
            pkgs.append(self.core_entry)
        if not pkgs:
            pkgs = [o.entry for o in self.app_options if o.allowed]
        for pkg in pkgs:
            cars = pkg.get("cars") or []
            if cars and sw not in cars:
                tested = ", ".join(str(c) for c in cars[:2])
                return t("card_sw_warning", sw=sw, tested=tested)
        return None

    # --- Install / Remove (Preparing -> Done) ---

    # feature: card.eject_option
    def set_eject_after_install(self, enabled: bool) -> None:
        with self._lock:
            self.eject_after_install = bool(enabled)

    # feature: card.factory_block
    def _block_choice(self, info: CardInfo) -> Optional[bool]:
        return None if info.factory_update == "none" else self.block_factory_update

    def set_block_factory_update(self, enabled: bool) -> None:
        with self._lock:
            self.block_factory_update = bool(enabled)
            self._recompute_plan_locked()
        self._emit("state_changed", state="card")

    def start_install(self, *, background: bool = True) -> bool:
        with self._lock:
            if self.state != "card" or self.card_info is None:
                return False
            self._recompute_plan_locked()
            if not self.selected_app_ids or self.plan is None or self.plan.blockers:
                return False
            plan_to_run = self.plan
            info = self.card_info
            core_entry = self.core_entry
            eject_after = self.eject_after_install
            self.preparing_action = "install"
            self.progress_fraction = 0.05
            self.progress_text = t("prep_step_check")
            self.apply_report = None
            self.done_message = ""
            self.eject_warning = None
            self.state = "preparing"
        self._emit("state_changed", state="preparing")
        self._run_task(
            lambda: self._run_prepare(plan_to_run, info, core_entry, eject_after=eject_after),
            background=background,
        )
        return True

    # feature: card.remove
    def start_remove(self, *, background: bool = True) -> bool:
        with self._lock:
            if self.state != "card" or self.card_info is None or self.core_entry is None:
                return False
            info = self.card_info
            core_entry = self.core_entry
            eject_after = self.eject_after_install
            restore_plan = make_plan(
                info,
                [],
                core_entry,
                action="restore",
                app_order=list(info.app_order) if info.app_order else None,
                block_factory=self._block_choice(info),
            )
            if restore_plan.blockers:
                self._enter_error(
                    t("refusal_card_title"),
                    t("refusal_card_body"),
                    back_state="card",
                    selected_drive=self.selected_drive,
                    card_info=info,
                )
                return False
            self.preparing_action = "restore"
            self.progress_fraction = 0.05
            self.progress_text = t("prep_step_check")
            self.apply_report = None
            self.done_message = ""
            self.eject_warning = None
            self.state = "preparing"
        self._emit("state_changed", state="preparing")
        self._run_task(
            lambda: self._run_prepare(restore_plan, info, core_entry, eject_after=eject_after),
            background=background,
        )
        return True

    def _set_progress(self, fraction: float, text: str) -> None:
        with self._lock:
            self.progress_fraction = max(0.0, min(1.0, fraction))
            self.progress_text = text
        self._emit("progress", fraction=self.progress_fraction, text=text)

    def _run_prepare(
        self,
        plan_to_run: Plan,
        info: CardInfo,
        core_entry: Optional[Dict[str, Any]],
        *,
        eject_after: bool = True,
    ) -> None:
        cache_dir = self.config_dir / "cache"
        pkg_paths: Dict[str, Path] = {}
        core_path: Optional[Path] = None

        items: List[Tuple[str, Dict[str, Any], bool]] = [
            (str(e.get("name") or e["id"]), e, False) for e in plan_to_run.packages
        ]
        if plan_to_run.arm_action is not None and core_entry is not None:
            items.append((str(core_entry.get("name") or "G80 Core"), core_entry, True))

        total_dl = max(1, len(items))
        for idx, (display_name, entry, is_core) in enumerate(items):
            self._set_progress(
                0.05 + 0.35 * (idx / total_dl),
                t("prep_step_download", name=display_name),
            )
            ldir = self._pkg_local_dirs.get((str(entry["id"]), str(entry["version"])))
            try:
                dl_path = download_get(
                    entry, cache_dir, local_dir=ldir, opener=self._opener
                )
            except Exception as exc:
                self._log(f"download_failed id={entry.get('id')} error={exc}")
                self._enter_error(
                    t("err_title"),
                    _map_exception_message(exc, pkg_name=display_name),
                    back_state="card",
                    selected_drive=self.selected_drive,
                    card_info=info,
                )
                return
            if is_core:
                core_path = dl_path
            else:
                pkg_paths[str(entry["id"])] = dl_path

        self._set_progress(0.45, t("prep_step_check"))
        try:
            for p_path in list(pkg_paths.values()) + ([core_path] if core_path else []):
                g80card.check_package(p_path)
        except Exception as exc:
            self._log(f"package_check_failed error={exc}")
            self._enter_error(
                t("err_title"),
                _map_exception_message(exc),
                back_state="card",
                selected_drive=self.selected_drive,
                card_info=info,
            )
            return

        # feature: flow.fail_safe
        if not self._card_still_the_same(plan_to_run, info, core_entry):
            self._enter_error(
                t("err_title"),
                t("err_drive"),
                back_state="insert",
                selected_drive=self.selected_drive,
                card_info=info,
            )
            return

        def _on_apply_progress(stage: str, cur: int, tot: int) -> None:
            if stage in ("prepare", "install"):
                self._set_progress(0.55, t("prep_step_write"))
            elif stage == "verify":
                frac = 0.70 + 0.22 * (cur / max(1, tot))
                self._set_progress(frac, t("prep_step_verify"))

        try:
            report = apply(
                plan_to_run,
                info.mount,
                pkg_paths=pkg_paths,
                core_path=core_path,
                progress=_on_apply_progress,
                config_dir=self.config_dir,
            )
        except Exception as exc:
            self._log(f"apply_failed mount={info.mount} error={exc}")
            self._enter_error(
                t("err_title"),
                _map_exception_message(exc),
                back_state="card",
                selected_drive=self.selected_drive,
                card_info=info,
            )
            return

        eject_warn: Optional[str] = None
        if eject_after:
            self._set_progress(0.95, t("prep_step_eject"))
            try:
                self._eject_fn(info.mount)
            except Exception as exc:  # noqa: BLE001 - the card is written and checked: any failure here is a warning
                self._log(f"eject_failed mount={info.mount} error={exc}")
                eject_warn = t("done_eject_warning")
        else:
            self._log(f"eject_skipped mount={info.mount}")

        # feature: flow.done
        # What the car will do with this card: an armed card brings up the update offer (also one armed by an
        # earlier run and not armed again now), any other card just carries apps.
        done_msg = (
            t("done_update_needed")
            if report.state.get("state") == "armed"
            else t("done_no_update")
        )
        if plan_to_run.block_factory is False:
            done_msg += "\n\n" + t("done_factory_open")
        with self._lock:
            self.apply_report = report
            self.done_message = done_msg
            self.eject_warning = eject_warn
            self.progress_fraction = 1.0
            self.state = "done"
        self._emit("state_changed", state="done")

    # --- Backup ---

    def default_backup_dir(self) -> Path:
        base = Path.home() / "Documents"
        name = f"G80 card backup {self._today_fn()}"
        cand = base / name
        suffix = 2
        while cand.exists() and any(cand.iterdir()):
            cand = base / f"{name} ({suffix})"
            suffix += 1
        return cand

    def open_backup(self) -> None:
        if self.card_info is None or self.is_busy():
            return
        with self._lock:
            self.backup_error = None
            self.backup_progress_text = ""
            self.backup_progress_fraction = 0.0
            self.state = "backup"
        self._emit("state_changed", state="backup")

    # feature: card.backup
    def start_backup(
        self, target_dir: Union[str, Path], *, background: bool = True
    ) -> bool:
        with self._lock:
            if self.card_info is None or self.backup_in_progress:
                return False
            card_root = Path(self.card_info.mount).resolve()
            dst_root = Path(target_dir).expanduser().resolve()
            if dst_root == card_root or dst_root.is_relative_to(card_root):
                self.backup_error = t("backup_err_inside_card")
                self._emit("error", message=self.backup_error)
                return False
            self.backup_error = None
            self.backup_done = False
            self.backup_in_progress = True
            self.backup_progress_fraction = 0.0
            self.backup_progress_text = t("backup_progress", done=0, total=0)
        self._emit("progress", fraction=0.0, text=self.backup_progress_text)
        self._run_task(
            lambda: self._run_backup(card_root, dst_root),
            background=background,
        )
        return True

    def _run_backup(self, card_root: Path, dst_root: Path) -> None:
        try:
            rel_dirs: List[Path] = []
            files_to_copy: List[Tuple[Path, Path]] = []
            for cur_root, dirnames, filenames in os.walk(card_root):
                dirnames.sort()
                rel_dir = Path(cur_root).relative_to(card_root)
                rel_dirs.append(rel_dir)
                for fname in sorted(filenames):
                    src_f = Path(cur_root) / fname
                    st = os.lstat(src_f)
                    if stat.S_ISREG(st.st_mode):
                        files_to_copy.append((src_f, rel_dir / fname))

            dst_root.mkdir(parents=True, exist_ok=True)
            for rel_dir in rel_dirs:
                (dst_root / rel_dir).mkdir(parents=True, exist_ok=True)

            total = len(files_to_copy)
            for idx, (src_f, rel_f) in enumerate(files_to_copy, start=1):
                dst_f = dst_root / rel_f
                # feature: card.copy_first
                # the backup is the owner's way back: every file is read back and compared with the card's
                h_src = hashlib.sha256()
                with open(src_f, "rb") as fin, open(dst_f, "wb") as fout:
                    while True:
                        chunk = fin.read(256 * 1024)
                        if not chunk:
                            break
                        h_src.update(chunk)
                        fout.write(chunk)
                    fout.flush()
                    os.fsync(fout.fileno())
                shutil.copystat(src_f, dst_f, follow_symlinks=False)
                if g80card.sha256_file(dst_f) != h_src.hexdigest():
                    raise OSError(f"backup copy of {rel_f} reads back different")
                frac = idx / max(1, total)
                msg = t("backup_progress", done=idx, total=total)
                with self._lock:
                    self.backup_progress_fraction = frac
                    self.backup_progress_text = msg
                self._emit("progress", fraction=frac, text=msg)

            self._log(f"backup_complete src={card_root} dst={dst_root} files={total}")
            with self._lock:
                self.backup_in_progress = False
                self.backup_done = True
                self.backup_path = str(dst_root)
                self.backup_count = total
                self.backup_progress_fraction = 1.0
                self.backup_progress_text = t("backup_done", count=total)
            self._emit("backup_done", path=str(dst_root), count=total)
        except Exception as exc:
            self._log(f"backup_failed src={card_root} dst={dst_root} error={exc}")
            with self._lock:
                self.backup_in_progress = False
                self.backup_error = t("backup_err_failed")
            self._emit("error", message=self.backup_error)

    # --- Sources ---

    def open_sources(self, *, background: bool = True) -> None:
        if self.is_busy():
            return
        with self._lock:
            self._return_from_sources = self.state if self.state != "sources" else self._return_from_sources
            self.sources_list = list_sources(self.config_dir)
            self.pending_source = None
            self.source_error = None
            self.source_status = None
            self.source_checking = False
            self._sources_dirty = False
            self.listed_sources = None
            self.listed_loading = True
            self.source_from_list = False
            self.state = "sources"
        self._emit("state_changed", state="sources")
        self._run_task(self._load_listed_sources, background=background)

    # feature: sources.third_party
    def _load_listed_sources(self) -> None:
        """The list of third-party sources. Not getting it stops nothing: the screen says so."""
        listed: Optional[List[ListedSource]] = None
        try:
            listed = fetch_listed(self._override_source, opener=self._opener)
        except Exception as exc:  # noqa: BLE001 - whatever it is, only the list is missing
            self._log(f"listed_sources_failed error={exc}")
        with self._lock:
            self.listed_sources = listed
            self.listed_loading = False
        if self.state == "sources":
            self._emit("listed_sources")

    def is_source_on(self, url: str) -> bool:
        return any(source_key(s.url) == source_key(url) for s in self.sources_list)

    def preview_listed_source(self, listed: ListedSource, *, background: bool = True) -> None:
        """Turn on, first step: the source checked against the key in the list, then the owner confirms."""
        self.preview_source(listed.url, pubkey_text=listed.pubkey_text, background=background, listed=listed)

    def preview_source(
        self,
        url_or_path: Union[str, Path],
        *,
        pubkey_text: Optional[str] = None,
        background: bool = True,
        listed: Optional[ListedSource] = None,
    ) -> None:
        raw = str(url_or_path).strip()
        if not raw:
            with self._lock:
                self.source_error = t("err_source_fetch")
            self._emit("error", message=self.source_error)
            return
        with self._lock:
            self.source_from_list = listed is not None
            self.source_checking = True
            self.source_error = None
            self.source_status = t("sources_checking")
            self.pending_source = None
        self._emit("state_changed", state="sources")
        self._run_task(
            lambda: self._run_preview_source(raw, pubkey_text, listed),
            background=background,
        )

    def _run_preview_source(
        self, raw: str, pubkey_text: Optional[str], listed: Optional[ListedSource] = None
    ) -> None:
        try:
            norm = normalize_source_url(raw)
            if is_default_source(norm):
                raise SourceError("already default source")
            pub = pubkey_text or _discover_pubkey(norm, opener=self._opener)
            pk = g80card.parse_pubkey(pub)
            parsed = fetch(
                norm,
                config_dir=self.config_dir,
                pubkey_text=pub,
                allow_tofu=True,
                pin_on_tofu=False,
                opener=self._opener,
            )
            preview = SourcePreview(
                url=norm,
                name=listed.name if listed is not None else str(parsed.get("name") or norm),
                key_id=pk.key_id.hex(),
                pubkey_text=pub,
                trust_warning=t("sources_third_warning" if listed is not None else "sources_trust_warning"),
            )
            with self._lock:
                self.source_checking = False
                self.pending_source = preview
                self.source_status = None
                self.source_error = None
            self._emit("source_preview", preview=preview)
        except Exception as exc:
            self._log(f"preview_source_failed url={raw} error={exc}")
            with self._lock:
                self.source_checking = False
                self.source_status = None
                self.pending_source = None
                self.source_error = _map_exception_message(exc)
            self._emit("error", message=self.source_error)

    def confirm_add_source(self, *, trusted: bool) -> bool:
        with self._lock:
            preview = self.pending_source
            if not trusted:
                self.source_error = t("sources_need_trust")
                self._emit("error", message=self.source_error)
                return False
            if preview is None:
                self.source_error = t("err_source_fetch")
                self._emit("error", message=self.source_error)
                return False
        try:
            added = add_source(
                preview.url,
                pubkey_text=preview.pubkey_text,
                name=preview.name,
                config_dir=self.config_dir,
                opener=self._opener,
            )
        except Exception as exc:
            self._log(f"add_source_failed url={preview.url} error={exc}")
            with self._lock:
                self.source_error = _map_exception_message(exc)
            self._emit("error", message=self.source_error)
            return False

        with self._lock:
            self.sources_list = list_sources(self.config_dir)
            self.pending_source = None
            self.source_error = None
            self.source_status = t("sources_added_ok", name=added.name)
            self._sources_dirty = True
        self._emit("source_added", name=added.name, url=added.url, key_id=added.key_id)
        return True

    def remove_configured_source(self, url: str) -> bool:
        try:
            removed = remove_source(url, config_dir=self.config_dir)
        except SourceError as exc:
            self._log(f"remove_source_failed url={url} error={exc}")
            with self._lock:
                self.source_error = _map_exception_message(exc)
            self._emit("error", message=self.source_error)
            return False
        with self._lock:
            self.sources_list = list_sources(self.config_dir)
            self.source_error = None
            if removed:
                self._sources_dirty = True
        self._emit("state_changed", state="sources")
        return removed

    def back_from_sources(self, *, background: bool = True) -> None:
        with self._lock:
            target = self._return_from_sources
            dirty = self._sources_dirty
            drive = self.selected_drive
            self._sources_dirty = False
            self.pending_source = None
            self.source_error = None
            self.source_status = None
        if target == "card" and drive is not None and dirty:
            with self._lock:
                if self._order_explicit:
                    self._draft_order_ids = [o.id for o in self.app_options] if self.custom_app_order else []
                else:
                    self._draft_order_ids = None
                self.loading_card = True
            self._run_task(lambda: self._inspect_and_load_card(drive), background=background)
        else:
            with self._lock:
                self.state = target if target in STATES else "welcome"
            self._emit("state_changed", state=self.state)

    # --- Error & Report ---

    def _enter_error(
        self,
        title: str,
        message: str,
        *,
        back_state: str,
        selected_drive: Optional[Drive] = None,
        card_info: Optional[CardInfo] = None,
    ) -> None:
        with self._lock:
            self.loading_card = False
            self.error_title = title
            self.error_message = message
            self._error_back_state = back_state
            self.can_save_report = True
            if selected_drive is not None:
                self.selected_drive = selected_drive
            if card_info is not None:
                self.card_info = card_info
            self.state = "error"
        self._emit("state_changed", state="error")

    def default_report_path(self) -> Path:
        return Path.home() / "Documents" / f"G80-Apps-report-{self._today_fn()}.zip"

    # feature: report.zip
    def save_report(self, out_zip: Union[str, Path]) -> Path:
        """Write a support zip with installer logs and any card g80probe/ reports."""
        target = Path(out_zip).expanduser()
        target.parent.mkdir(parents=True, exist_ok=True)
        mount_path: Optional[Path] = None
        if self.card_info is not None:
            mount_path = Path(self.card_info.mount)
        elif self.selected_drive is not None:
            mount_path = Path(self.selected_drive.mount)

        with zipfile.ZipFile(target, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            log_path = get_log_path(self.config_dir)
            if log_path.parent.is_dir():
                for cand in sorted(log_path.parent.glob("installer.log*")):
                    if cand.is_file():
                        zf.write(cand, arcname=f"installer_log/{cand.name}")
            if mount_path is not None and (mount_path / "g80probe").is_dir():
                probe_dir = mount_path / "g80probe"
                for root_dir, dirnames, filenames in os.walk(probe_dir):
                    dirnames.sort()
                    for fname in sorted(filenames):
                        full_p = Path(root_dir) / fname
                        if full_p.is_file():
                            rel = full_p.relative_to(mount_path).as_posix()
                            zf.write(full_p, arcname=rel)

        self._log(f"report_saved path={target}")
        self._emit("report_saved", path=str(target))
        return target
