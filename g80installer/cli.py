"""Command-line interface for g80installer (python3 -m g80installer)."""

import argparse
import os
from pathlib import Path
import sys
from typing import Any, Dict, List, Optional, Sequence
import zipfile

from . import __version__
from ._platform import g80card, get_config_dir
from .apply import ApplyError, apply, get_log_path
from .factory import block, unblock
from .download import DownloadError, get as download_get
from .drives import DriveError, eject, list_drives
from .plan import Plan, make_plan
from .recognize import RecognizeError, inspect
from .sources import (
    SOURCE_TRUST_WARNING,
    SourceError,
    add_source,
    default_source,
    fetch,
    fetch_local_folder,
    fetch_listed,
    list_sources,
    remove_source,
    source_key,
)
from .texts import TEXTS, t


def _format_bytes(num_bytes: int) -> str:
    if num_bytes >= 1024 * 1024 * 1024:
        return f"{num_bytes / (1024 * 1024 * 1024):.1f} GB"
    if num_bytes >= 1024 * 1024:
        return f"{num_bytes / (1024 * 1024):.1f} MB"
    if num_bytes >= 1024:
        return f"{num_bytes / 1024:.1f} KB"
    return f"{num_bytes} B"


def _build_parsers():
    top = argparse.ArgumentParser(
        prog="g80installer",
        description="G80 Apps Installer CLI for Genesis G80 map SD cards and USB sticks",
    )
    top.add_argument(
        "-V",
        "--version",
        action="version",
        version=f"G80 Apps Installer {__version__}",
    )
    sub = top.add_subparsers(dest="cmd", required=True)
    subs: Dict[str, argparse.ArgumentParser] = {}

    subs["list-drives"] = sub.add_parser(
        "list-drives", help="List mounted removable drives"
    )

    ins = sub.add_parser("inspect", help="Inspect a mounted card or USB stick")
    ins.add_argument("mount", help="Mount path or card folder")
    subs["inspect"] = ins

    src = sub.add_parser("sources", help="List, add, or remove package sources")
    src_sub = src.add_subparsers(dest="sources_cmd")
    src_add = src_sub.add_parser("add", help="Add and pin a package source (TOFU)")
    src_add.add_argument("url", help="Source URL or local folder")
    src_add.add_argument("--pub", default=None, help="Path to minisign .pub file")
    src_add.add_argument("--name", default=None, help="Display name override")
    src_add.add_argument("--yes", action="store_true", help="Skip trust confirmation")
    src_rm = src_sub.add_parser("remove", help="Remove a user-added source")
    src_rm.add_argument("url", help="Source URL or local folder to remove")
    src_sub.add_parser("listed", help="Show the list of third-party sources (all off until added)")
    src_on = src_sub.add_parser("enable", help="Turn on a source of that list, with the key the list gives")
    src_on.add_argument("url", help="Its URL, as 'sources listed' shows it")
    src_on.add_argument("--yes", action="store_true", help="Skip trust confirmation")
    subs["sources"] = src

    avail = sub.add_parser("available", help="List available packages from a source")
    avail.add_argument("--source", default=None, help="Source URL or local folder")
    subs["available"] = avail

    inst = sub.add_parser(
        "install", help="Install selected apps (and core if needed) onto a card"
    )
    inst.add_argument("mount", help="Card mount path")
    src_grp = inst.add_mutually_exclusive_group()
    src_grp.add_argument("--source", default=None, help="Source URL (default: built-in source)")
    src_grp.add_argument(
        "--local", default=None, help="Local folder with index.json, .minisig, .pub, and .g80pkg files"
    )
    inst.add_argument("ids", nargs="+", help="App package IDs to place on the card")
    inst.add_argument("--no-eject", action="store_true", help="Do not eject after verification")
    inst.add_argument("--yes", action="store_true", help="Proceed without interactive y/N prompt")
    subs["install"] = inst

    rem = sub.add_parser(
        "remove", help="Arm card to restore the factory SiriusXM Data app (keeping apps)"
    )
    rem.add_argument("mount", help="Card mount path")
    rem_grp = rem.add_mutually_exclusive_group()
    rem_grp.add_argument("--source", default=None, help="Source URL for g80.core")
    rem_grp.add_argument("--local", default=None, help="Local folder for g80.core")
    rem.add_argument("--no-eject", action="store_true", help="Do not eject after verification")
    rem.add_argument("--yes", action="store_true", help="Proceed without interactive y/N prompt")
    subs["remove"] = rem

    fac = sub.add_parser("factory-update", help="Block or allow the Genesis software update on a map card")
    fac.add_argument("mount", help="Card mount path")
    fac.add_argument("choice", choices=("block", "allow"), help="block: the car never offers it; allow: as it came")
    subs["factory-update"] = fac

    rep = sub.add_parser(
        "report", help="Zip the installer log and card g80probe/ reports"
    )
    rep.add_argument("mount", help="Card mount path")
    rep.add_argument("out_zip", help="Output .zip file path")
    subs["report"] = rep

    gui_p = sub.add_parser("gui", help="Start the G80 Apps desktop window")
    gui_p.add_argument(
        "--fake-drives",
        default=None,
        metavar="FOLDER",
        help="Treat every subfolder of FOLDER as a removable drive (no real eject)",
    )
    gui_p.add_argument(
        "--source",
        default=None,
        metavar="URL_OR_DIR",
        help="Use a custom source URL or local signed source folder",
    )
    subs["gui"] = gui_p

    return top, subs


def _confirm_prompt(prompt: str) -> bool:
    sys.stdout.write(prompt)
    sys.stdout.flush()
    line = sys.stdin.readline()
    if not line:
        return False
    return line.strip().lower() in ("y", "yes")


def _print_plan(plan: Plan) -> None:
    print(f"Plan ({plan.action}):")
    for line in plan.summary_lines:
        print(f"  * {line}")
    if plan.warnings:
        print("Warnings:")
        for w in plan.warnings:
            print(f"  ! {w}")
    if plan.blockers:
        print("Blockers:")
        for b in plan.blockers:
            print(f"  X {b}")


def _find_core_entry(index: Dict[str, Any]) -> Optional[Dict[str, Any]]:
    return g80card.newest_index_package(index, "g80.core", "999999.0.0")


def _cmd_list_drives() -> int:
    drives = list_drives()
    if not drives:
        print("No removable drives found.")
        return 0
    for d in drives:
        print(
            f"{d.mount}\tlabel={d.label or '-'}\tfs={d.fs or '-'}\t"
            f"size={_format_bytes(d.size_bytes)}\tfree={_format_bytes(d.free_bytes)}\t"
            f"device={d.device}\tkind={d.kind_hint}"
        )
    return 0


def _cmd_inspect(mount: str) -> int:
    info = inspect(mount)
    print(f"Mount: {info.mount}")
    print(f"Kind: {info.kind} (medium: {info.medium})")
    print(f"Card software version: {info.card_sw_version or 'unknown'}")
    print(f"Factory update on the card: {info.factory_update}")
    print(f"Card state: {info.card_state} (action: {info.action})")
    print(f"Apps on card: {', '.join(info.apps) if info.apps else 'none'}")
    if info.app_order:
        print(f"App order: {', '.join(info.app_order)}")
    print(f"Free space: {_format_bytes(info.free_bytes)} / {_format_bytes(info.total_bytes)}")
    if info.car_report is not None:
        cr = info.car_report
        print(
            f"Car report ({cr.folder}): status={cr.status} "
            f"shell={cr.shell_version or 'unknown'} "
            f"launcher={cr.launcher_version or 'unknown'} "
            f"result={cr.result_code or 'unknown'}"
        )
    else:
        print("Car report: none (car versions unknown)")
    if info.problems:
        print("Problems:")
        for p in info.problems:
            print(f"  ! {p}")
    return 0


def _cmd_sources(args: argparse.Namespace, config_dir: Path) -> int:
    scmd = getattr(args, "sources_cmd", None)
    if scmd is None:
        for s in list_sources(config_dir=config_dir):
            tag = "default" if s.is_default else "added"
            kid = s.key_id or "no-key"
            print(f"[{tag}] {s.name}\t{s.url}\tkey={kid}")
        return 0

    if scmd == "add":
        pub_text = Path(args.pub).read_text(encoding="utf-8") if args.pub else None
        if not args.yes:
            print(SOURCE_TRUST_WARNING)
            if pub_text:
                pk = g80card.parse_pubkey(pub_text)
                print(f"Key ID: {pk.key_id.hex()}")
            if not _confirm_prompt(f"Add source {args.url}? [y/N]: "):
                print("Cancelled.")
                return 1
        src = add_source(
            args.url,
            pubkey_text=pub_text,
            name=args.name,
            config_dir=config_dir,
        )
        print(f"Added source {src.name} ({src.url}) key={src.key_id}")
        return 0

    if scmd == "listed":
        for e in fetch_listed():
            print(f"{e.name} by {e.maintainer}\t{e.url}\tcode={e.repo}\t{e.description}")
        return 0

    if scmd == "enable":
        entry = next((e for e in fetch_listed() if source_key(e.url) == source_key(args.url)), None)
        if entry is None:
            sys.stderr.write(f"Not on the list of third-party sources: {args.url}\n")
            return 1
        if not args.yes:
            print(t("sources_third_warning"))
            print(f"Code: {entry.repo}")
            if not _confirm_prompt(f"Turn on {entry.name}? [y/N]: "):
                print("Cancelled.")
                return 1
        src = add_source(entry.url, pubkey_text=entry.pubkey_text, name=entry.name, config_dir=config_dir)
        print(f"Turned on {src.name} ({src.url}) key={src.key_id}")
        return 0

    if scmd == "remove":
        removed = remove_source(args.url, config_dir=config_dir)
        if not removed:
            sys.stderr.write(f"Source not found: {args.url}\n")
            return 1
        print(f"Removed source {args.url}")
        return 0

    return 2


def _cmd_available(args: argparse.Namespace, config_dir: Path) -> int:
    target = args.source if args.source else default_source()
    index = fetch(target, config_dir=config_dir)
    print(f"Source: {index['name']} ({len(index['packages'])} package entries)")
    for pkg in index["packages"]:
        req = pkg.get("requires") or {}
        req_str = req.get("core", "-")
        media = ",".join(pkg.get("media") or ["sd", "usb"])
        desc = pkg.get("description", "")
        print(
            f"  {pkg['id']}\t{pkg['version']}\t{pkg['type']}\t"
            f"media={media}\trequires={req_str}\t{desc}"
        )
    return 0


def _load_index_and_local_dir(args: argparse.Namespace, config_dir: Path):
    if args.local:
        index, local_dir = fetch_local_folder(args.local)
        return index, local_dir
    target = args.source if args.source else default_source()
    index = fetch(target, config_dir=config_dir)
    return index, None


def _cmd_install(args: argparse.Namespace, config_dir: Path) -> int:
    card_info = inspect(args.mount)
    index, local_dir = _load_index_and_local_dir(args, config_dir)

    core_entry = _find_core_entry(index)
    if core_entry is not None:
        target_core_ver = str(core_entry["version"])
    elif card_info.car_report and card_info.car_report.launcher_version:
        target_core_ver = card_info.car_report.launcher_version
    else:
        target_core_ver = "0.0.0"

    selected_entries: List[Dict[str, Any]] = []
    for pkg_id in args.ids:
        entry = g80card.newest_index_package(index, pkg_id, target_core_ver)
        if entry is None:
            has_any = any(p.get("id") == pkg_id for p in index.get("packages", []))
            if has_any:
                sys.stderr.write(
                    f"g80installer: no version of {pkg_id!r} fits core {target_core_ver}\n"
                )
            else:
                sys.stderr.write(
                    f"g80installer: package {pkg_id!r} not found in source\n"
                )
            return 1
        selected_entries.append(entry)

    plan = make_plan(
        card_info,
        selected_entries,
        core_entry,
        action="install",
        app_order=card_info.app_order or None,
    )
    _print_plan(plan)
    if plan.blockers:
        return 1

    if not args.yes:
        if not _confirm_prompt("Proceed with writing card? [y/N]: "):
            print("Cancelled.")
            return 1

    cache_dir = config_dir / "cache"
    pkg_paths: Dict[str, Path] = {}
    for entry in plan.packages:
        pkg_paths[str(entry["id"])] = download_get(
            entry, cache_dir, local_dir=local_dir
        )

    core_path: Optional[Path] = None
    if plan.arm_action is not None and core_entry is not None:
        core_path = download_get(core_entry, cache_dir, local_dir=local_dir)

    report = apply(
        plan,
        args.mount,
        pkg_paths=pkg_paths,
        core_path=core_path,
        config_dir=config_dir,
    )
    print(
        f"Verified {report.verified_files} files ({_format_bytes(report.verified_bytes)}); "
        f"apps: {', '.join(report.apps) if report.apps else 'none'}; "
        f"state: {report.state['state']}."
    )

    if not args.no_eject:
        eject(args.mount)
        print(f"Ejected {args.mount}.")

    if report.state.get("state") == "armed":
        print(TEXTS["done_update_needed"])
    else:
        print(TEXTS["done_no_update"])
    return 0


def _cmd_remove(args: argparse.Namespace, config_dir: Path) -> int:
    card_info = inspect(args.mount)
    index, local_dir = _load_index_and_local_dir(args, config_dir)
    core_entry = _find_core_entry(index)

    plan = make_plan(
        card_info,
        [],
        core_entry,
        action="restore",
        app_order=card_info.app_order or None,
    )
    _print_plan(plan)
    if plan.blockers:
        return 1

    if not args.yes:
        if not _confirm_prompt("Proceed with arming restore? [y/N]: "):
            print("Cancelled.")
            return 1

    cache_dir = config_dir / "cache"
    assert core_entry is not None
    core_path = download_get(core_entry, cache_dir, local_dir=local_dir)
    report = apply(
        plan,
        args.mount,
        pkg_paths={},
        core_path=core_path,
        config_dir=config_dir,
    )
    print(
        f"Verified {report.verified_files} files ({_format_bytes(report.verified_bytes)}); "
        f"state: {report.state['state']} ({report.state['action']})."
    )
    if not args.no_eject:
        eject(args.mount)
        print(f"Ejected {args.mount}.")
    print(
        TEXTS["done_update_needed"]
    )
    return 0


# feature: card.factory_block
def _cmd_factory_update(args: argparse.Namespace) -> int:
    info = inspect(args.mount)
    if info.factory_update == "none":
        sys.stderr.write("g80installer: this card has no factory update to block\n")
        return 1
    written = block(args.mount) if args.choice == "block" else unblock(args.mount)
    g80card.sync_volume(args.mount)
    for path, sha in written:
        if g80card.sha256_file(path) != sha:
            raise ApplyError(f"verification failed for {path}")
    now = inspect(args.mount)
    print(f"Factory update on the card: {now.factory_update} (card software {now.card_sw_version or 'unknown'}).")
    return 0


def _cmd_report(args: argparse.Namespace, config_dir: Path) -> int:
    mount_path = Path(args.mount)
    if not mount_path.is_dir():
        raise RecognizeError(f"mount folder does not exist: {args.mount}")

    out_zip = Path(args.out_zip)
    out_zip.parent.mkdir(parents=True, exist_ok=True)
    added = 0

    with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        log_path = get_log_path(config_dir)
        for cand in sorted(log_path.parent.glob("installer.log*")):
            if cand.is_file():
                zf.write(cand, arcname=f"installer_log/{cand.name}")
                added += 1

        probe_dir = mount_path / "g80probe"
        if probe_dir.is_dir():
            for root_dir, dirnames, filenames in os.walk(probe_dir):
                dirnames.sort()
                for fname in sorted(filenames):
                    full_p = Path(root_dir) / fname
                    if full_p.is_file():
                        rel = full_p.relative_to(mount_path).as_posix()
                        zf.write(full_p, arcname=rel)
                        added += 1

    print(f"Wrote {out_zip} ({added} files)")
    return 0


def _cmd_gui(args: argparse.Namespace, config_dir: Path) -> int:
    try:
        from .gui import run_gui
    except ModuleNotFoundError as exc:
        sys.stderr.write(f"g80installer: Tkinter GUI is unavailable ({exc})\n")
        return 1
    return run_gui(
        fake_drives_dir=args.fake_drives,
        source=args.source,
        config_dir=config_dir,
    )


# feature: ref.cli
def main(
    argv: Optional[Sequence[str]] = None,
    *,
    config_dir: Optional[Path] = None,
) -> int:
    raw_argv = list(sys.argv[1:] if argv is None else argv)
    if getattr(sys, "frozen", False):
        raw_argv = [a for a in raw_argv if not a.startswith("-psn_")]

    top, subs = _build_parsers()

    if not raw_argv and getattr(sys, "frozen", False):
        raw_argv = ["gui"]
    elif raw_argv and (
        raw_argv[0] in ("--fake-drives", "--source")
        or raw_argv[0].startswith(("--fake-drives=", "--source="))
    ):
        raw_argv = ["gui", *raw_argv]

    if not raw_argv or raw_argv[0] in ("-h", "--help", "-V", "--version"):
        top.parse_args(raw_argv if raw_argv else ["-h"])
        return 0

    cmd = raw_argv[0]
    if cmd not in subs:
        top.parse_args(raw_argv)
        return 2

    if cmd == "sources":
        args = subs[cmd].parse_args(raw_argv[1:])
    else:
        args = subs[cmd].parse_intermixed_args(raw_argv[1:])
    args.cmd = cmd

    cfg = config_dir if config_dir is not None else get_config_dir()

    try:
        if cmd == "list-drives":
            return _cmd_list_drives()
        if cmd == "inspect":
            return _cmd_inspect(args.mount)
        if cmd == "sources":
            return _cmd_sources(args, cfg)
        if cmd == "available":
            return _cmd_available(args, cfg)
        if cmd == "install":
            return _cmd_install(args, cfg)
        if cmd == "remove":
            return _cmd_remove(args, cfg)
        if cmd == "factory-update":
            return _cmd_factory_update(args)
        if cmd == "report":
            return _cmd_report(args, cfg)
        if cmd == "gui":
            return _cmd_gui(args, cfg)
    except (
        DriveError,
        RecognizeError,
        SourceError,
        DownloadError,
        ApplyError,
        g80card.CardError,
        g80card.PackageError,
        g80card.MinisignError,
        OSError,
        ValueError,
    ) as exc:
        sys.stderr.write(f"g80installer: {exc}\n")
        return 1

    return 2
