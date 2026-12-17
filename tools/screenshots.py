#!/usr/bin/env python3
"""Capture screenshots of every G80 Apps GUI screen using --fake-drives."""

from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

REPO_ROOT = Path(__file__).resolve().parents[1]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from g80installer.flow import Flow, list_fake_drives, make_fake_eject
from g80installer.sources import add_source
from g80installer.texts import TEXTS
from tests.helpers import OTHER_SEED_HEX, build_local_signed_source, make_synthetic_map_card


def _capture_window(root, out_path: Path) -> bool:
    if sys.platform != "darwin":
        print(f"SKIP screenshot {out_path.name}: automatic capture implemented for macOS")
        return False
    root.lift()
    root.attributes("-topmost", True)
    root.update_idletasks()
    root.update()
    time.sleep(0.15)
    root.update()

    # Include the macOS title bar (~28 px above winfo_rooty).
    x = root.winfo_rootx()
    y = max(0, root.winfo_rooty() - 28)
    w = root.winfo_width()
    h = root.winfo_height() + 28
    res = subprocess.run(
        ["screencapture", "-x", "-R", f"{x},{y},{w},{h}", str(out_path)],
        capture_output=True,
        text=True,
        check=False,
    )
    root.attributes("-topmost", False)
    if res.returncode != 0 or not out_path.is_file() or out_path.stat().st_size == 0:
        print(f"SKIP screenshot {out_path.name}: screencapture failed ({res.stderr.strip()})")
        return False
    return True


# feature: dev.screenshots
def main() -> int:
    try:
        import tkinter as tk
    except ImportError as exc:
        print(f"SKIP screenshots: tkinter unavailable ({exc})")
        return 0

    try:
        root = tk.Tk()
    except Exception as exc:
        print(f"SKIP screenshots: display unavailable ({exc})")
        return 0

    from g80installer.gui import G80App

    out_dir = REPO_ROOT / "docs" / "screens"
    out_dir.mkdir(parents=True, exist_ok=True)

    tmp = Path(tempfile.mkdtemp(prefix="g80inst_screens_"))
    captured = []
    try:
        cfg = tmp / "cfg"
        src_dir = tmp / "source"
        build_local_signed_source(src_dir)
        add_source(src_dir, config_dir=cfg)

        extra_src = tmp / "extra_source"
        build_local_signed_source(extra_src, seed=bytes.fromhex(OTHER_SEED_HEX))

        drives_dir = tmp / "fake_drives"
        drives_dir.mkdir()
        make_synthetic_map_card(
            drives_dir / "GENESIS_SD", sw_version="DH.USA.SOP.10.099"
        )
        (drives_dir / "USB_STICK").mkdir()

        flow = Flow(
            config_dir=cfg,
            list_drives_fn=lambda: list_fake_drives(drives_dir),
            eject_fn=make_fake_eject(config_dir=cfg),
            today_fn=lambda: "2026-12-14",
        )
        app = G80App(root, flow, enable_timers=False)
        # a neutral folder, not the developer's home (screenshots are published)
        app._backup_dir_var.set("/Users/you/Documents/G80 card backup 2026-12-14")
        root.geometry("940x680+80+60")

        def snap(fname: str) -> None:
            p = out_dir / fname
            if _capture_window(root, p):
                captured.append(p)

        # 1. Welcome
        snap("01_welcome.png")

        # 2. Insert (picker showing fake drives)
        flow.next_from_welcome(background=False)
        app.process_events()
        snap("02_insert.png")

        # 3. Card (map card with CarPlay ticked + version warning)
        flow.select_drive(flow.drives[0], background=False)
        app.process_events()
        snap("03_card.png")

        # 4. Backup
        flow.open_backup()
        app.process_events()
        snap("04_backup.png")
        flow.back()
        app.process_events()

        # 5. Sources (showing list + pending source preview with trust warning)
        flow.open_sources()
        flow.preview_source(extra_src, background=False)
        app.process_events()
        snap("05_sources.png")
        flow.back()
        app.process_events()

        # 6. Preparing
        flow.state = "preparing"
        flow.preparing_action = "install"
        flow.progress_fraction = 0.65
        flow.progress_text = TEXTS["prep_step_write"]
        app.render()
        snap("06_preparing.png")

        # 7. Done (run real install on fake map card)
        flow.state = "card"
        flow.start_install(background=False)
        app.process_events()
        snap("07_done.png")

        # 8. Error / Refusal
        flow._enter_error(
            TEXTS["refusal_magic_title"],
            TEXTS["refusal_magic_body"],
            back_state="insert",
        )
        app.process_events()
        snap("08_error.png")

        app.destroy()
    finally:
        try:
            root.destroy()
        except Exception:
            pass
        shutil.rmtree(tmp, ignore_errors=True)

    print(f"Captured {len(captured)} screenshot(s) in {out_dir}")
    for p in captured:
        print(f"  {p.relative_to(REPO_ROOT)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
