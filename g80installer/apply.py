"""Apply a validated plan to a card, clean AppleDouble files, sync, verify, and log."""

from dataclasses import dataclass
import logging
from logging.handlers import RotatingFileHandler
import os
from pathlib import Path
import shutil
import stat
import tempfile
import json
import zipfile
from typing import Callable, Dict, List, Optional, Sequence, Tuple, Union

from ._platform import g80card, get_config_dir
from .factory import block, factory_update, unblock
from .plan import Plan


class ApplyError(RuntimeError):
    """Raised when applying or verifying card writes fails."""


ProgressCallback = Callable[[str, int, int], None]


@dataclass(frozen=True)
class ApplyReport:
    """Summary returned by apply() after verification."""

    mount: str
    arm_action: Optional[str]
    apps: List[str]
    verified_files: int
    verified_bytes: int
    removed_dot_files: int
    state: Dict[str, object]


def get_log_path(config_dir: Optional[Union[str, Path]] = None) -> Path:
    """Return the path to the rotating installer log file."""
    cfg = Path(config_dir) if config_dir is not None else get_config_dir()
    return cfg / "installer.log"


def _write_log(message: str, config_dir: Optional[Union[str, Path]] = None) -> None:
    log_path = get_log_path(config_dir)
    log_path.parent.mkdir(parents=True, exist_ok=True)
    logger = logging.getLogger(f"g80installer.apply.{os.getpid()}")
    logger.setLevel(logging.INFO)
    logger.propagate = False
    handler = RotatingFileHandler(
        str(log_path),
        maxBytes=256 * 1024,
        backupCount=3,
        encoding="utf-8",
    )
    try:
        handler.setFormatter(logging.Formatter("%(asctime)s %(levelname)s %(message)s"))
        logger.addHandler(handler)
        logger.info(message)
        handler.flush()
    finally:
        logger.removeHandler(handler)
        handler.close()


# feature: apply.clean_dot_files
def clean_dot_underscore_files(mount: Union[str, Path]) -> int:
    """Remove macOS AppleDouble '._*' files at the card root and under g80apps/."""
    root = Path(mount)
    removed = 0
    if root.is_dir():
        for entry in os.listdir(root):
            if entry.startswith("._"):
                p = root / entry
                if p.is_file() or p.is_symlink():
                    p.unlink()
                    removed += 1

    g_dir = root / "g80apps"
    if g_dir.is_dir():
        for dirpath, _dirnames, filenames in os.walk(g_dir):
            for fname in filenames:
                if fname.startswith("._"):
                    p = Path(dirpath) / fname
                    if p.is_file() or p.is_symlink():
                        p.unlink()
                        removed += 1
    return removed


def _expected_core_targets(
    core_meta: Dict[str, object], arm_action: str
) -> List[Tuple[Path, str]]:
    """Map core package files to their on-card relative paths for the given arm action."""
    files_map: Dict[str, str] = core_meta["files"]  # type: ignore[assignment]
    expected: List[Tuple[Path, str]] = []
    for arcname, sha in sorted(files_map.items()):
        if arcname == "payload/AppUpgrade":
            expected.append((Path("AppUpgrade"), sha))
        elif arcname.startswith("payload/installer/"):
            rel = arcname[len("payload/installer/"):]
            if rel == f"manifest.{arm_action}":
                expected.append((Path("g80apps") / ".installer" / "manifest", sha))
            elif rel.startswith("manifest."):
                continue
            elif rel.startswith("guide/") or rel.startswith("tools/"):
                expected.append((Path("g80apps") / ".installer" / rel, sha))
            elif rel.startswith("payload/"):
                if arm_action != "stock":
                    expected.append((Path("g80apps") / ".installer" / rel, sha))
            elif rel.startswith("tree/") or rel == "launcher.list":
                if arm_action == "install":
                    expected.append((Path("g80apps") / ".installer" / rel, sha))
    return expected


INSTALLED_RECORD = ".package.json"
ORDER_FILE = ".order.json"


# feature: card.app_order
def write_app_order(root: Path, order: Sequence[str]) -> List[Tuple[Path, str]]:
    """Write the preferred launcher tile order to g80apps/.order.json (copy-first). Returns [(path, sha256)]."""
    ids = [str(aid) for aid in order if isinstance(aid, str) and aid]
    if not ids:
        return []
    data = (json.dumps({"order": ids}, indent=2) + "\n").encode("utf-8")
    dst = root / "g80apps" / ORDER_FILE
    g80card.write_file_copy_first(dst, data, mode=0o644)
    return [(dst, g80card.sha256_bytes(data))]


def write_installed_records(root: Path, app_pkg_paths: Sequence[Union[str, Path]]) -> List[Tuple[Path, str]]:
    """Put each app package's own package.json at g80apps/<id>/.package.json (what version is on the card).

    The desktop installer's addition after g80card's install: the launcher reads only app.json, and pack_app
    leaves dot files out, so the record changes nothing else on the card. Returns [(path, sha256)] to verify.
    """
    written: List[Tuple[Path, str]] = []
    for ap in app_pkg_paths:
        with zipfile.ZipFile(ap, "r") as zf:
            data = zf.read("package.json")
        app_id = str(json.loads(data.decode("utf-8"))["id"])
        dst = root / "g80apps" / app_id / INSTALLED_RECORD
        g80card.write_file_copy_first(dst, data, mode=0o644)  # temp file, read back, rename (card.copy_first)
        written.append((dst, g80card.sha256_bytes(data)))
    return written


def _parse_state_root_hashes(state_path: Path) -> List[Tuple[str, str]]:
    if not state_path.is_file():
        return []
    out: List[Tuple[str, str]] = []
    for line in state_path.read_text(encoding="utf-8", errors="replace").splitlines():
        parts = line.split()
        if len(parts) >= 3 and parts[0] == "root":
            out.append((parts[1], parts[2]))
    return out


# feature: apply.verify
def verify_written_files(
    mount: Union[str, Path],
    app_pkg_paths: Sequence[Union[str, Path]],
    *,
    core_path: Optional[Union[str, Path]] = None,
    arm_action: Optional[str] = None,
    extra_expected: Optional[Sequence[Tuple[Path, str]]] = None,
    progress: Optional[ProgressCallback] = None,
) -> Tuple[int, int]:
    """Re-read every written file on disk and verify its sha256 against the packages."""
    root = Path(mount)
    checks: List[Tuple[Path, str]] = []

    for ap in app_pkg_paths:
        meta = g80card.read_package(ap)
        app_id = str(meta["id"])
        files_map: Dict[str, str] = meta["files"]  # type: ignore[assignment]
        for arcname, expected_sha in sorted(files_map.items()):
            rel = arcname[len("payload/"):]
            checks.append((root / "g80apps" / app_id / rel, expected_sha))

    if arm_action is not None and core_path is not None:
        core_meta = g80card.read_package(core_path)
        for rel_path, expected_sha in _expected_core_targets(core_meta, arm_action):
            checks.append((root / rel_path, expected_sha))
        for fname, expected_sha in _parse_state_root_hashes(
            root / "g80apps" / ".installer" / "STATE"
        ):
            checks.append((root / fname, expected_sha))

    if extra_expected:
        for disk_p, expected_sha in extra_expected:
            checks.append((disk_p, expected_sha))

    total = len(checks)
    verified_bytes = 0
    for idx, (target_path, expected_sha) in enumerate(checks, start=1):
        if not target_path.is_file():
            raise ApplyError(f"verification failed: missing written file {target_path}")
        actual_sha = g80card.sha256_file(target_path)
        if actual_sha != expected_sha:
            raise ApplyError(
                f"verification failed for {target_path}: "
                f"expected sha256 {expected_sha}, got {actual_sha}"
            )
        verified_bytes += target_path.stat().st_size
        if progress is not None:
            progress("verify", idx, total)

    return total, verified_bytes


def _copy_dir_plain_with_hashes(src: Path, dst: Path) -> List[Tuple[Path, str]]:
    """Copy a directory tree using plain Python I/O and return [(dst_file, sha256)]."""
    recorded: List[Tuple[Path, str]] = []
    dst.mkdir(parents=True, exist_ok=True)
    for cur_root, dirs, files in os.walk(src):
        rel = Path(cur_root).relative_to(src)
        dirs[:] = sorted(d for d in dirs if not d.startswith("."))
        target_dir = dst / rel
        target_dir.mkdir(parents=True, exist_ok=True)
        for fname in sorted(files):
            if fname.startswith("._"):
                continue
            src_f = Path(cur_root) / fname
            dst_f = target_dir / fname
            st = os.lstat(src_f)
            if not stat.S_ISREG(st.st_mode):
                continue
            data = src_f.read_bytes()
            g80card.write_file_copy_first(dst_f, data, mode=0o755 if (st.st_mode & 0o111) else 0o644)
            recorded.append((dst_f, g80card.sha256_bytes(data)))
    return recorded


# feature: card.arm, card.stash, card.ver_patch, card.templates, card.copy_first, apply.sync
def apply(
    plan: Plan,
    mount: Union[str, Path],
    *,
    pkg_paths: Optional[Dict[str, Union[str, Path]]] = None,
    core_path: Optional[Union[str, Path]] = None,
    progress: Optional[ProgressCallback] = None,
    config_dir: Optional[Union[str, Path]] = None,
    update_dir: Optional[Union[str, Path]] = None,
) -> ApplyReport:
    """Execute a Plan on ``mount``, clean ``._*`` files, sync, and verify every written file."""
    if plan.blockers:
        raise ApplyError("cannot apply blocked plan: " + "; ".join(plan.blockers))

    root = Path(mount)
    if not root.is_dir():
        raise ApplyError(f"card mount does not exist: {mount}")

    if plan.arm_action is not None and core_path is None:
        raise ApplyError("plan requires arming, but no core_path was provided")

    pkg_map = pkg_paths or {}
    app_pkg_paths: List[Path] = []
    for entry in plan.packages:
        pid = str(entry["id"])
        if pid not in pkg_map:
            raise ApplyError(f"missing local package path for {pid!r}")
        app_pkg_paths.append(Path(pkg_map[pid]))

    if progress is not None:
        progress("prepare", 0, 1)

    tmp_dir: Optional[Path] = None
    extra_kept_dirs: List[Tuple[str, Path]] = []
    extra_verified: List[Tuple[Path, str]] = []
    was_blocked = False

    try:
        # For "Remove from my car" (restore), preserve existing g80apps/<id> directories.
        if plan.keep_existing_apps:
            g_dir = root / "g80apps"
            if g_dir.is_dir():
                tmp_dir = Path(tempfile.mkdtemp(prefix="g80inst_keep_"))
                for name in sorted(os.listdir(g_dir)):
                    if name.startswith("."):
                        continue
                    app_dir = g_dir / name
                    if not app_dir.is_dir():
                        continue
                    if (app_dir / "app.json").is_file():
                        try:
                            out_pkg = tmp_dir / f"{name}.g80pkg"
                            from .recognize import read_installed_version

                            # keep the version the card says it has (app.json's version is the protocol's)
                            g80card.pack_app(app_dir, out_pkg, version=read_installed_version(app_dir))
                            app_pkg_paths.append(out_pkg)
                            continue
                        except g80card.PackageError:
                            pass
                    backup_dir = tmp_dir / "raw" / name
                    _copy_dir_plain_with_hashes(app_dir, backup_dir)
                    extra_kept_dirs.append((name, backup_dir))

        if progress is not None:
            progress("install", 0, 1)

        try:
            # The block comes off first: g80card makes our own offer from the card's own version (factory.py).
            was_blocked = factory_update(root) == "blocked"
            want_block = was_blocked if plan.block_factory is None else plan.block_factory
            unblock(root)
            g80card.install_card(
                root,
                core_pkg=core_path,
                arm=plan.arm_action,
                update_dir=update_dir,
                app_pkgs=app_pkg_paths,
            )

            for app_name, backup_dir in extra_kept_dirs:
                dst_dir = root / "g80apps" / app_name
                extra_verified.extend(_copy_dir_plain_with_hashes(backup_dir, dst_dir))

            extra_verified.extend(write_installed_records(root, app_pkg_paths))
            if plan.app_order:
                extra_verified.extend(write_app_order(root, plan.app_order))
            if want_block:
                extra_verified.extend(block(root))
                was_blocked = False      # done: nothing to put back below
        except g80card.ReadBackError as exc:
            # a file that did not read back what was written: "verification failed: ..." (err_verify)
            raise ApplyError(str(exc)) from exc
        except g80card.CardError as exc:
            raise ApplyError(f"g80card install failed: {exc}") from exc
        except OSError as exc:
            # The card said no: a locked card (the switch on its side), a read-only mount, a full or worn card.
            # The plain words for that are err_write ("check that the lock switch is off").
            raise ApplyError(f"could not write to the card: {exc}") from exc
        removed_dots = clean_dot_underscore_files(root)
        g80card.sync_volume(root)

        verified_files, verified_bytes = verify_written_files(
            root,
            app_pkg_paths,
            core_path=core_path,
            arm_action=plan.arm_action,
            extra_expected=extra_verified,
            progress=progress,
        )
        g80card.sync_volume(root)

        final_state = g80card.card_state(root)
        _write_log(
            f"apply mount={root} action={plan.action} arm={plan.arm_action} "
            f"apps={','.join(final_state['apps']) or 'none'} "
            f"verified_files={verified_files} verified_bytes={verified_bytes} "
            f"removed_dots={removed_dots} factory_update={factory_update(root)}",
            config_dir=config_dir,
        )

        return ApplyReport(
            mount=str(root),
            arm_action=plan.arm_action,
            apps=list(final_state["apps"]),
            verified_files=verified_files,
            verified_bytes=verified_bytes,
            removed_dot_files=removed_dots,
            state=final_state,
        )
    except Exception as exc:
        if was_blocked:
            try:
                block(root)     # a run that failed half way must not leave the factory update open
            except Exception as again:  # noqa: BLE001 - the first error is the one to show
                _write_log(f"factory_block_failed mount={root} error={again}", config_dir=config_dir)
        _write_log(
            f"apply_failed mount={root} action={plan.action} error={exc}",
            config_dir=config_dir,
        )
        raise
    finally:
        if tmp_dir is not None and tmp_dir.exists():
            shutil.rmtree(tmp_dir, ignore_errors=True)
