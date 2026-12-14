"""Headless tests for Flow state machine and plain-language wording rules."""

import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

from g80installer._platform import g80card
from g80installer.apply import apply
from g80installer.download import DownloadError
from g80installer.flow import Flow, list_fake_drives, make_fake_eject
from g80installer.plan import make_plan
from g80installer.sources import add_source, list_sources
from g80installer.texts import TEXTS
from tests.helpers import (
    OTHER_SEED_HEX,
    build_local_signed_source,
    make_synthetic_map_card,
)


FORBIDDEN_WORDS = ("mount", "armed", "payload", "manifest", "sha256", "index")


class TestTextsAndFlow(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="g80inst_flow_"))
        self.cfg = self.tmp / "cfg"
        self.src_dir = self.tmp / "source"
        self.index = build_local_signed_source(self.src_dir)
        self.drives_root = self.tmp / "fake_drives"
        self.drives_root.mkdir(parents=True, exist_ok=True)
        self.eject_logs = []

        # Pre-add local signed test source to config for default flow tests.
        add_source(self.src_dir, config_dir=self.cfg)

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def _make_flow(self, *, override_source=None, opener=None) -> Flow:
        return Flow(
            config_dir=self.cfg,
            list_drives_fn=lambda: list_fake_drives(self.drives_root),
            eject_fn=make_fake_eject(config_dir=self.cfg, log_sink=self.eject_logs),
            opener=opener,
            override_source=override_source,
            today_fn=lambda: "2026-12-14",
        )

    def test_texts_have_no_jargon_and_fit_160_chars(self):
        self.assertGreater(len(TEXTS), 20)
        for key, value in TEXTS.items():
            self.assertIsInstance(value, str, key)
            self.assertLessEqual(
                len(value), 160, f"TEXTS[{key!r}] exceeds 160 chars ({len(value)})"
            )
            low = value.lower()
            for word in FORBIDDEN_WORDS:
                self.assertNotRegex(
                    low,
                    rf"\b{re.escape(word)}\b",
                    f"TEXTS[{key!r}] contains forbidden word {word!r}: {value!r}",
                )
                self.assertNotIn(
                    word,
                    low,
                    f"TEXTS[{key!r}] contains forbidden substring {word!r}: {value!r}",
                )

    def test_flow_does_not_import_tkinter(self):
        flow_src = (
            Path(__file__).resolve().parents[1] / "g80installer" / "flow.py"
        ).read_text(encoding="utf-8")
        self.assertNotIn("import tkinter", flow_src)
        self.assertNotIn("from tkinter", flow_src)

    def test_welcome_to_done_map_card_update_needed(self):
        make_synthetic_map_card(self.drives_root / "GENESIS_SD")
        flow = self._make_flow()
        self.assertEqual(flow.state, "welcome")

        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")
        summary = flow.card_summary()
        self.assertEqual(summary["title"], TEXTS["card_title_map"])
        self.assertTrue(summary["can_continue"])

        by_id = {opt.id: opt for opt in flow.app_options}
        self.assertTrue(by_id["carplay"].allowed)
        self.assertTrue(by_id["carplay"].selected_by_default)
        self.assertTrue(by_id["q20"].allowed)
        self.assertFalse(by_id["q20"].selected_by_default)
        self.assertIn("carplay", flow.selected_app_ids)

        started = flow.start_install(background=True)
        self.assertTrue(started)
        events = flow.wait_idle()

        self.assertEqual(flow.state, "done")
        self.assertEqual(flow.done_message, TEXTS["done_update_needed"])
        self.assertTrue(any(e.kind == "progress" for e in events))
        self.assertEqual(len(self.eject_logs), 1)
        self.assertEqual(
            g80card.card_state(self.drives_root / "GENESIS_SD")["apps"], ["carplay"]
        )

    def test_blank_usb_stick_greys_out_carplay_with_usb_note(self):
        stick = self.drives_root / "USB_STICK"
        stick.mkdir()

        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")

        summary = flow.card_summary()
        self.assertIn(TEXTS["card_usb_note"], summary["notes"])

        by_id = {opt.id: opt for opt in flow.app_options}
        self.assertFalse(by_id["carplay"].allowed)
        self.assertFalse(by_id["carplay"].selected_by_default)
        self.assertIn("USB", by_id["carplay"].reason or "")
        self.assertTrue(by_id["q20"].allowed)

        # Selecting carplay must be ignored because it is not allowed on USB.
        flow.toggle_app("carplay", True)
        self.assertNotIn("carplay", flow.selected_app_ids)

        # Selecting q20 works and prepares the stick.
        flow.toggle_app("q20", True)
        self.assertTrue(flow.card_summary()["can_continue"])
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        self.assertEqual(flow.done_message, TEXTS["done_update_needed"])

    def test_armed_card_with_uptodate_car_report_skips_update_needed(self):
        card = make_synthetic_map_card(self.drives_root / "ARMED_SD")
        core_entry = next(p for p in self.index["packages"] if p["id"] == "g80.core")
        q20_entry = next(p for p in self.index["packages"] if p["id"] == "q20")
        info = flow_inspect_via_plan(card, [q20_entry], core_entry, self.src_dir, self.cfg)
        self.assertEqual(info, "armed")

        # Write a newest C5 car report indicating 1.5.0 is already on the car.
        rep_dir = card / "g80probe" / "install_20261214_100000_1"
        rep_dir.mkdir(parents=True)
        (rep_dir / "RESULT_CODE").write_text("installed\n", encoding="utf-8")
        (rep_dir / "REPORT.txt").write_text(
            "RESULT: INSTALLED\nthis card installs shell 1.0.2, launcher 1.5.0\n",
            encoding="utf-8",
        )

        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")
        summary = flow.card_summary()
        self.assertIn("1.5.0", summary["car_line"])

        # Add CarPlay (already armed with matching core 1.5.0 -> no Update needed!).
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        self.assertEqual(flow.done_message, TEXTS["done_no_update"])

    def test_magic_card_shows_clear_refusal_screen(self):
        magic = make_synthetic_map_card(self.drives_root / "MAGIC_SD")
        (magic / "AppUpgrade.oem").write_bytes(b"OEM")

        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "error")
        self.assertEqual(flow.error_title, TEXTS["refusal_magic_title"])
        self.assertEqual(flow.error_message, TEXTS["refusal_magic_body"])
        self.assertTrue(flow.can_save_report)

    def test_version_warning_for_untested_car_software(self):
        make_synthetic_map_card(
            self.drives_root / "OLDER_SW_SD", sw_version="DH.USA.SOP.10.099"
        )
        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")
        summary = flow.card_summary()
        self.assertTrue(summary["can_continue"])
        self.assertTrue(
            any(
                "10.099" in note and "most likely work" in note
                for note in summary["notes"]
            )
        )

    def test_download_failure_enters_error_screen_and_saves_report(self):
        card = make_synthetic_map_card(self.drives_root / "ERR_SD")
        probe = card / "g80probe" / "check_20261214_080000_1"
        probe.mkdir(parents=True)
        (probe / "REPORT.txt").write_text("RESULT: CHECK\n", encoding="utf-8")

        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")

        with patch(
            "g80installer.flow.download_get",
            side_effect=DownloadError("simulated network outage"),
        ):
            flow.start_install(background=False)

        self.assertEqual(flow.state, "error")
        self.assertTrue(flow.can_save_report)
        self.assertNotIn("sha256", flow.error_message.lower())
        self.assertIn("internet", flow.error_message.lower())

        out_zip = self.tmp / "support_report.zip"
        saved = flow.save_report(out_zip)
        self.assertTrue(saved.is_file())
        with zipfile.ZipFile(saved, "r") as zf:
            names = set(zf.namelist())
            self.assertIn("installer_log/installer.log", names)
            self.assertIn("g80probe/check_20261214_080000_1/REPORT.txt", names)

    def test_backup_copies_whole_card_and_refuses_target_inside_card(self):
        card = make_synthetic_map_card(self.drives_root / "BACKUP_SD")
        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")

        flow.open_backup()
        self.assertEqual(flow.state, "backup")

        # Refuse folder inside the card itself.
        ok_bad = flow.start_backup(card / "my_backup", background=False)
        self.assertFalse(ok_bad)
        self.assertEqual(flow.backup_error, TEXTS["backup_err_inside_card"])

        # Refuse the card root itself.
        ok_root = flow.start_backup(card, background=False)
        self.assertFalse(ok_root)
        self.assertEqual(flow.backup_error, TEXTS["backup_err_inside_card"])

        # Valid target outside the card copies all files identically.
        backup_dst = self.tmp / "card_backup"
        ok_good = flow.start_backup(backup_dst, background=True)
        self.assertTrue(ok_good)
        flow.wait_idle()
        self.assertTrue(flow.backup_done)

        src_files = sorted(
            p.relative_to(card).as_posix() for p in card.rglob("*") if p.is_file()
        )
        dst_files = sorted(
            p.relative_to(backup_dst).as_posix()
            for p in backup_dst.rglob("*")
            if p.is_file()
        )
        self.assertEqual(src_files, dst_files)
        self.assertEqual(flow.backup_count, len(src_files))

    def test_sources_add_requires_trust_tick_and_cannot_remove_default(self):
        second_src = self.tmp / "second_source"
        build_local_signed_source(
            second_src, seed=bytes.fromhex(OTHER_SEED_HEX), launcher_v="1.5.1"
        )

        flow = self._make_flow()
        flow.open_sources()
        self.assertEqual(flow.state, "sources")

        flow.preview_source(second_src, background=False)
        self.assertIsNotNone(flow.pending_source)
        self.assertEqual(
            flow.pending_source.trust_warning, TEXTS["sources_trust_warning"]
        )
        self.assertEqual(len(flow.pending_source.key_id), 16)

        # Refuses without trust tick.
        added_no_trust = flow.confirm_add_source(trusted=False)
        self.assertFalse(added_no_trust)
        self.assertEqual(flow.source_error, TEXTS["sources_need_trust"])
        self.assertEqual(len(list_sources(self.cfg)), 2)

        # Succeeds once trust is ticked.
        added_ok = flow.confirm_add_source(trusted=True)
        self.assertTrue(added_ok)
        self.assertEqual(len(list_sources(self.cfg)), 3)

        # Removing default source is refused; removing added source works.
        default_url = list_sources(self.cfg)[0].url
        self.assertFalse(flow.remove_configured_source(default_url))
        self.assertTrue(flow.remove_configured_source(str(second_src)))
        self.assertEqual(len(list_sources(self.cfg)), 2)

    def test_multiple_drives_and_remove_from_car(self):
        make_synthetic_map_card(self.drives_root / "CARD_A")
        (self.drives_root / "STICK_B").mkdir()

        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "insert")
        self.assertEqual(len(flow.drives), 2)

        flow.select_drive(flow.drives[0], background=False)
        self.assertEqual(flow.state, "card")

        flow.start_remove(background=False)
        self.assertEqual(flow.state, "done")
        self.assertEqual(flow.done_message, TEXTS["done_update_needed"])
        st = g80card.card_state(self.drives_root / "CARD_A")
        self.assertEqual(st["state"], "armed")
        self.assertEqual(st["action"], "restore")


def flow_inspect_via_plan(card: Path, entries, core_entry, src_dir: Path, cfg: Path) -> str:
    from g80installer.recognize import inspect as rec_inspect

    info = rec_inspect(card)
    p = make_plan(info, entries, core_entry, action="install")
    rep = apply(
        p,
        card,
        pkg_paths={e["id"]: src_dir / f"{e['id']}-{e['version']}.g80pkg" for e in entries},
        core_path=src_dir / f"g80.core-{core_entry['version']}.g80pkg",
        config_dir=cfg,
    )
    return str(rep.state["state"])


if __name__ == "__main__":
    unittest.main()
