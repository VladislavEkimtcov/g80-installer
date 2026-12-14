"""Smoke test that builds every GUI screen once when Tk + display are available."""

from pathlib import Path
import shutil
import tempfile
import unittest

from g80installer.flow import Flow, list_fake_drives, make_fake_eject
from g80installer.sources import add_source
from g80installer.texts import TEXTS
from tests.helpers import build_local_signed_source, make_synthetic_map_card


def _try_create_tk():
    try:
        import tkinter as tk
    except ImportError as exc:
        return None, f"tkinter unavailable: {exc}"
    try:
        root = tk.Tk()
        root.withdraw()
        root.update_idletasks()
        return root, None
    except Exception as exc:
        return None, f"display unavailable: {exc}"


class TestGUISmoke(unittest.TestCase):
    def test_build_every_screen_with_fake_drives(self):
        root, skip_reason = _try_create_tk()
        if root is None:
            print(f"SKIP ({skip_reason})")
            self.skipTest(skip_reason)

        tmp = Path(tempfile.mkdtemp(prefix="g80inst_gui_smoke_"))
        try:
            from g80installer.gui import G80App

            cfg = tmp / "cfg"
            src_dir = tmp / "source"
            build_local_signed_source(src_dir)
            add_source(src_dir, config_dir=cfg)

            drives_dir = tmp / "fake_drives"
            drives_dir.mkdir()
            make_synthetic_map_card(drives_dir / "GENESIS_SD")
            (drives_dir / "USB_STICK").mkdir()

            flow = Flow(
                config_dir=cfg,
                list_drives_fn=lambda: list_fake_drives(drives_dir),
                eject_fn=make_fake_eject(config_dir=cfg),
                today_fn=lambda: "2026-12-14",
            )
            app = G80App(root, flow, enable_timers=False)
            self.assertEqual(root.title(), TEXTS["app_title"])
            min_w, min_h = root.minsize()
            self.assertGreaterEqual(min_w, 900)
            self.assertGreaterEqual(min_h, 650)

            # 1. welcome
            root.update_idletasks()

            # 2. insert (multiple fake drives -> picker)
            flow.next_from_welcome(background=False)
            app.process_events()
            root.update_idletasks()
            self.assertEqual(flow.state, "insert")

            # 3. card
            flow.select_drive(flow.drives[0], background=False)
            app.process_events()
            root.update_idletasks()
            self.assertEqual(flow.state, "card")

            # 4. backup
            flow.open_backup()
            app.process_events()
            root.update_idletasks()
            self.assertEqual(flow.state, "backup")
            flow.back()
            app.process_events()

            # 5. sources (with preview)
            flow.open_sources()
            flow.preview_source(src_dir, background=False)
            app.process_events()
            root.update_idletasks()
            self.assertEqual(flow.state, "sources")
            flow.back()
            app.process_events()

            # 6. preparing (render snapshot directly before completion)
            flow.state = "preparing"
            flow.progress_fraction = 0.5
            flow.progress_text = TEXTS["prep_step_write"]
            app.render()
            root.update_idletasks()

            # 7. done
            flow.state = "card"
            flow.start_install(background=False)
            app.process_events()
            root.update_idletasks()
            self.assertEqual(flow.state, "done")

            # 8. error
            flow._enter_error(
                TEXTS["refusal_magic_title"],
                TEXTS["refusal_magic_body"],
                back_state="insert",
            )
            app.process_events()
            root.update_idletasks()
            self.assertEqual(flow.state, "error")

            app.destroy()
        finally:
            try:
                root.destroy()
            except Exception:
                pass
            shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    unittest.main()
