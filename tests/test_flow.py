"""Headless tests for Flow state machine and plain-language wording rules."""

import json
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
from g80installer.sources import SourceError, add_source, fetch, list_sources
from g80installer.texts import TEXTS, t
from tests.helpers import (
    OTHER_SEED_HEX,
    build_local_signed_source,
    make_synthetic_map_card,
)


FORBIDDEN_WORDS = ("mount", "armed", "payload", "manifest", "sha256", "index")


def _disarm_like_the_car(card: Path) -> None:
    """What the car's installer leaves after INSTALLED: the card's own root files back, STATE disarmed."""
    inst = card / "g80apps" / ".installer"
    for f in sorted((inst / "stash").iterdir()):
        shutil.copyfile(f, card / f.name)
    st = inst / "STATE"
    st.write_text(st.read_text(encoding="utf-8").replace("state armed", "state disarmed"), encoding="utf-8")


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

    def test_blank_usb_stick_allows_carplay_with_usb_warning(self):
        stick = self.drives_root / "USB_STICK"
        stick.mkdir()

        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")

        summary = flow.card_summary()
        self.assertEqual(summary["title"], TEXTS["card_title_blank"])
        self.assertIn(TEXTS["card_usb_note"], summary["notes"])

        by_id = {opt.id: opt for opt in flow.app_options}
        self.assertTrue(by_id["carplay"].allowed)
        self.assertIsNone(by_id["carplay"].reason)
        self.assertFalse(by_id["carplay"].selected_by_default)
        self.assertTrue(by_id["q20"].allowed)

        # CarPlay is not ticked by default on USB, but can be ticked with a warning.
        flow.toggle_app("carplay", True)
        self.assertIn("carplay", flow.selected_app_ids)
        self.assertEqual(flow.plan.blockers, [])
        self.assertIn(TEXTS["card_usb_note"], flow.plan.warnings)
        self.assertTrue(flow.card_summary()["can_continue"])

        flow.toggle_app("q20", True)
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        self.assertEqual(flow.done_message, TEXTS["done_update_needed"])

    def test_blank_and_apps_sd_card_allows_carplay_with_sd_warning(self):
        from g80installer.drives import Drive

        sd_card = self.drives_root / "BLANK_SD"
        sd_card.mkdir()

        def _sd_drive():
            return [
                Drive(
                    mount=str(sd_card),
                    label="BLANK_SD",
                    fs="FAT32",
                    size_bytes=32_000_000_000,
                    free_bytes=30_000_000_000,
                    device="/dev/disk4s1",
                    kind_hint="sd",
                )
            ]

        flow = Flow(
            config_dir=self.cfg,
            list_drives_fn=_sd_drive,
            eject_fn=make_fake_eject(config_dir=self.cfg, log_sink=self.eject_logs),
            today_fn=lambda: "2026-12-14",
        )
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")

        summary = flow.card_summary()
        self.assertEqual(summary["title"], TEXTS["card_title_blank_sd"])
        self.assertIn(TEXTS["card_sd_note"], summary["notes"])
        self.assertTrue(summary["can_continue"])

        by_id = {opt.id: opt for opt in flow.app_options}
        self.assertTrue(by_id["carplay"].allowed)
        self.assertTrue(by_id["carplay"].selected_by_default)
        self.assertEqual(flow.plan.blockers, [])
        self.assertIn(TEXTS["card_sd_note"], flow.plan.warnings)

        flow.toggle_app("q20", True)
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        self.assertEqual(g80card.card_state(sd_card)["apps"], ["carplay", "q20"])

        # Re-inserting that non-map SD card shows the SD apps title and warning.
        flow.start_over()
        flow.next_from_welcome(background=False)
        summary2 = flow.card_summary()
        self.assertEqual(summary2["title"], TEXTS["card_title_apps_sd"])
        self.assertIn(TEXTS["card_sd_note"], summary2["notes"])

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

        # Add CarPlay (already armed with the matching core 1.5.0: not armed again). The card is still armed,
        # so the car will offer the update: the done screen must say so (it used to say "apps are ready").
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        self.assertIsNone(flow.apply_report.arm_action)
        self.assertEqual(flow.apply_report.state["state"], "armed")
        self.assertEqual(flow.done_message, TEXTS["done_update_needed"])

    def test_disarmed_card_with_uptodate_car_says_apps_ready(self):
        card = make_synthetic_map_card(self.drives_root / "DONE_SD")
        core_entry = next(p for p in self.index["packages"] if p["id"] == "g80.core")
        q20_entry = next(p for p in self.index["packages"] if p["id"] == "q20")
        flow_inspect_via_plan(card, [q20_entry], core_entry, self.src_dir, self.cfg)
        # the car ran it and disarmed the card (STATE disarmed), and reports 1.5.0
        _disarm_like_the_car(card)
        rep = card / "g80probe" / "install_20261214_100000_1"
        rep.mkdir(parents=True)
        (rep / "RESULT_CODE").write_text("installed\n", encoding="utf-8")
        (rep / "REPORT.txt").write_text("this card installs shell 1.0.2, launcher 1.5.0\n", encoding="utf-8")
        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")
        self.assertEqual(flow.card_summary()["updates"], [])
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        self.assertEqual(flow.apply_report.state["state"], "disarmed")
        self.assertEqual(flow.done_message, TEXTS["done_no_update"])

    def test_trimmed_card_is_a_map_card_carplay_ticked_no_warning(self):
        card = self.drives_root / "TRIMMED_SD"
        (card / "Bin").mkdir(parents=True)
        (card / "Bin" / "AppNavi").write_bytes(b"map program")
        (card / "G80MapTrimmer.json").write_text("{}", encoding="utf-8")
        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        summary = flow.card_summary()
        self.assertEqual(summary["title"], TEXTS["card_title_map"])
        self.assertEqual([n for n in summary["notes"] if "not a map card" in n], [])
        self.assertTrue(next(o for o in flow.app_options if o.id == "carplay").selected_by_default)
        self.assertEqual(flow.plan.warnings, [])
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        self.assertEqual((card / "Bin" / "AppNavi").read_bytes(), b"map program")

    def test_installed_versions_recorded_and_updates_offered(self):
        card = make_synthetic_map_card(self.drives_root / "GENESIS_SD")
        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        flow.set_selected_apps(["carplay", "q20"])
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        rec = json.loads((card / "g80apps" / "carplay" / ".package.json").read_text(encoding="utf-8"))
        self.assertEqual((rec["id"], rec["version"]), ("carplay", "1.2.0"))

        # pretend the card holds older versions, and the car an older system
        for app_id, old in (("carplay", "1.1.0"), ("q20", "1.1.0")):
            p = card / "g80apps" / app_id / ".package.json"
            meta = json.loads(p.read_text(encoding="utf-8"))
            meta["version"] = old
            p.write_text(json.dumps(meta), encoding="utf-8")
        _disarm_like_the_car(card)
        rep = card / "g80probe" / "install_20261214_100000_1"
        rep.mkdir(parents=True)
        (rep / "RESULT_CODE").write_text("installed\n", encoding="utf-8")
        (rep / "REPORT.txt").write_text("this card installs shell 1.0.2, launcher 1.4.0\n", encoding="utf-8")

        flow.start_over()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")
        summary = flow.card_summary()
        self.assertEqual(summary["updates"], [
            TEXTS["card_update_line"].format(name=TEXTS["card_update_system_name"], old="1.4.0", new="1.5.0"),
            TEXTS["card_update_line"].format(name="CarPlay", old="1.1.0", new="1.2.0"),
        ])
        self.assertEqual(summary["primary_text"], TEXTS["btn_update_card"])
        by_id = {o.id: o for o in flow.app_options}
        self.assertTrue(by_id["carplay"].is_update)
        self.assertFalse(by_id["q20"].is_update)  # 1.1.0 is the newest q20 here
        self.assertEqual(flow.selected_app_ids, {"carplay", "q20"})
        self.assertEqual(flow.plan.arm_action, "install")
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        self.assertEqual(flow.done_message, TEXTS["done_update_needed"])
        rec = json.loads((card / "g80apps" / "carplay" / ".package.json").read_text(encoding="utf-8"))
        self.assertEqual(rec["version"], "1.2.0")

        # the card now carries 1.5.0 for the car (the car still says 1.4.0): nothing more to offer
        # an up-to-date card offers nothing and keeps "Continue"
        flow.start_over()
        flow.next_from_welcome(background=False)
        summary = flow.card_summary()
        self.assertEqual(summary["updates"], [])
        self.assertEqual(summary["primary_text"], TEXTS["btn_continue"])

    def test_card_apps_named_from_the_card_when_no_source_lists_them(self):
        card = make_synthetic_map_card(self.drives_root / "GENESIS_SD")
        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        flow.set_selected_apps(["carplay", "q20"])
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        # an empty (but valid) source: what the owner's published source serves before any release is listed
        empty = self.tmp / "empty_source"
        empty.mkdir()
        index = (json.dumps({"format": 1, "name": "Empty", "updated": "2026-12-14T06:46:00Z", "packages": []}) + "\n").encode()
        (empty / "index.json").write_bytes(index)
        from tests.helpers import load_test_seed
        seed = load_test_seed()
        (empty / "key.pub").write_text(g80card.pubkey_text(seed), encoding="utf-8")
        (empty / "index.json.minisig").write_text(g80card.sign_minisig(seed, index), encoding="utf-8")
        flow = self._make_flow(override_source=empty)
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")
        summary = flow.card_summary()
        self.assertEqual(summary["on_card_line"], TEXTS["card_on_card_apps"].format(apps="CarPlay, Twenty Questions"))
        self.assertEqual(summary["blocker_text"], TEXTS["card_no_apps_available"])
        self.assertFalse(summary["can_continue"])

    def test_remove_keeps_installed_versions(self):
        card = make_synthetic_map_card(self.drives_root / "GENESIS_SD")
        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        flow.start_install(background=False)
        flow.start_over()
        flow.next_from_welcome(background=False)
        self.assertTrue(flow.start_remove(background=False))
        self.assertEqual(flow.state, "done")
        rec = json.loads((card / "g80apps" / "carplay" / ".package.json").read_text(encoding="utf-8"))
        self.assertEqual(rec["version"], "1.2.0")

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

    # feature: flow.fail_safe
    def test_card_swapped_after_the_card_screen_is_not_written(self):
        card = make_synthetic_map_card(self.drives_root / "SWAP_SD")
        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")
        # while the person reads the card screen, another card goes into the slot (here: a magic card)
        (card / "AppUpgrade.oem").write_bytes(b"oem")
        self.assertTrue(flow.start_install(background=False))
        self.assertEqual(flow.state, "error")
        self.assertEqual(flow.error_message, t("err_drive"))
        self.assertFalse((card / "g80apps").exists(), "nothing written to the other card")
        self.assertEqual(self.eject_logs, [])
        flow.back()
        self.assertEqual(flow.state, "insert", "Try again: pick the card again")

    def test_unexpected_failure_in_the_background_ends_on_the_error_screen(self):
        make_synthetic_map_card(self.drives_root / "BOOM_SD")
        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        with patch("g80installer.flow.apply", side_effect=RuntimeError("a bug nobody saw coming")):
            self.assertTrue(flow.start_install(background=True))
            flow.wait_idle(timeout=30)
        self.assertEqual(flow.state, "error", "not stuck on the preparing screen")
        self.assertEqual(flow.error_message, t("err_generic"))
        self.assertFalse(flow.is_busy(), "the window can close again")

    def test_any_eject_failure_is_only_a_warning(self):
        make_synthetic_map_card(self.drives_root / "EJECT_SD")
        flow = Flow(
            config_dir=self.cfg,
            list_drives_fn=lambda: list_fake_drives(self.drives_root),
            eject_fn=lambda mount: (_ for _ in ()).throw(OSError("the slot said no")),
            today_fn=lambda: "2026-12-14",
        )
        flow.next_from_welcome(background=False)
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        self.assertEqual(flow.eject_warning, t("done_eject_warning"))

    def test_factory_update_is_blocked_unless_unticked(self):
        from g80installer.factory import factory_update

        card = self.drives_root / "BLOCK_SD"
        make_synthetic_map_card(card)
        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.card_summary()["block_factory"], True)
        self.assertEqual(flow.card_summary()["block_factory_note"], t("card_block_factory_on"))
        self.assertTrue(flow.start_install(background=False))
        self.assertEqual(flow.done_message, t("done_update_needed"))
        self.assertEqual(factory_update(card), "blocked")
        flow.start_over()
        flow.next_from_welcome(background=False)
        flow.set_block_factory_update(False)
        self.assertEqual(flow.card_summary()["block_factory_note"], t("card_block_factory_off"))
        self.assertTrue(flow.start_install(background=False))
        self.assertIn(t("done_factory_open"), flow.done_message)
        self.assertEqual(factory_update(card), "open")

    def test_eject_after_install_can_be_unchecked_for_install_and_remove(self):
        make_synthetic_map_card(self.drives_root / "KEEP_SD")
        flow = self._make_flow()
        self.assertTrue(flow.eject_after_install)
        flow.next_from_welcome(background=False)
        flow.set_eject_after_install(False)
        self.assertFalse(flow.eject_after_install)
        self.assertTrue(flow.start_install(background=False))
        events = flow.wait_idle()
        self.assertEqual(flow.state, "done")
        self.assertEqual(self.eject_logs, [])
        self.assertIsNone(flow.eject_warning)
        self.assertFalse(
            any(e.kind == "progress" and e.data.get("text") == t("prep_step_eject") for e in events)
        )
        # Stays unchecked across Start over and skips eject on remove too.
        flow.start_over()
        self.assertFalse(flow.eject_after_install)
        flow.next_from_welcome(background=False)
        self.assertTrue(flow.start_remove(background=False))
        self.assertEqual(flow.state, "done")
        self.assertEqual(self.eject_logs, [])
        self.assertIsNone(flow.eject_warning)
        # Re-enabling ejects again.
        flow.set_eject_after_install(True)
        flow.start_over()
        flow.next_from_welcome(background=False)
        self.assertTrue(flow.start_install(background=False))
        self.assertEqual(flow.state, "done")
        self.assertEqual(len(self.eject_logs), 1)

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

    def _added_source(self, name, packages, seed_hex=OTHER_SEED_HEX):
        """Another signed folder whose apps are q20's package under other ids and versions (list only)."""
        d = self.tmp / name
        d.mkdir()
        q20 = next(p for p in self.index["packages"] if p["id"] == "q20")
        core = next(p for p in self.index["packages"] if p["id"] == "g80.core")
        pkgs = [{**(core if i == "g80.core" else q20), "id": i, "version": v, "name": f"{name} {i}"} for i, v in packages]
        raw = json.dumps({"format": 1, "name": name, "updated": "2026-12-30T00:00:00Z", "packages": pkgs}).encode()
        seed = bytes.fromhex(seed_hex)
        (d / "index.json").write_bytes(raw)
        (d / "index.json.minisig").write_text(g80card.sign_minisig(seed, raw), encoding="utf-8")
        (d / "key.pub").write_text(g80card.pubkey_text(seed), encoding="utf-8")
        return d

    def _on_card_screen(self, flow):
        make_synthetic_map_card(self.drives_root / "MAP_SD")
        flow.next_from_welcome(auto_poll=False, background=False)
        flow.poll_drives(background=False)
        if flow.state != "card":
            flow.select_drive(flow.drives[0], background=False)
        self.assertEqual(flow.state, "card", flow.error_message)

    def test_an_added_source_cannot_replace_the_system_or_an_app(self):
        add_source(self._added_source("Sam", [("g80.core", "99.0.0"), ("carplay", "99.0.0"), ("weather", "1.0.0")]),
                   config_dir=self.cfg)
        flow = self._make_flow()
        self._on_card_screen(flow)
        opts = {o.id: o for o in flow.app_options}
        self.assertEqual(flow.core_entry["version"], "1.5.0")
        self.assertEqual(opts["carplay"].version, "1.2.0")
        self.assertEqual(opts["weather"].source_name, "Sam")
        self.assertFalse(opts["weather"].selected_by_default)

    def test_a_dead_added_source_is_named_and_stops_nothing(self):
        d = self._added_source("Sam", [("weather", "1.0.0")])
        add_source(d, config_dir=self.cfg)
        shutil.rmtree(d)
        flow = self._make_flow()
        self._on_card_screen(flow)
        self.assertEqual([o.id for o in flow.app_options], ["carplay", "q20"])
        self.assertIn(t("card_source_failed", name="Sam"), flow.card_summary()["notes"])
        # but with no source at all there is nothing to show: the error screen, as before
        shutil.rmtree(self.src_dir)
        flow.select_drive(flow.drives[0], background=False)
        self.assertEqual(flow.state, "error")

    def test_third_party_list_is_off_until_turned_on(self):
        flow = self._make_flow(override_source=self.src_dir)
        flow.open_sources(background=False)
        self.assertEqual([s.maintainer for s in flow.listed_sources], ["Sam"])
        self.assertFalse(flow.is_source_on(flow.listed_sources[0].url))
        theirs = self._added_source("whatever the source says", [("weather", "1.0.0")])
        served = []

        def opener(req, timeout=None):
            served.append(req.full_url)
            return open(theirs / req.full_url.rsplit("/", 1)[1], "rb")

        flow._opener = opener
        flow.preview_listed_source(flow.listed_sources[0], background=False)
        self.assertEqual(flow.pending_source.name, "Sam's G80 Apps")  # as listed, not as the source says
        self.assertEqual(flow.pending_source.trust_warning, TEXTS["sources_third_warning"])
        self.assertFalse([u for u in served if u.endswith(".pub")])  # the key comes from the list
        self.assertEqual(len(list_sources(self.cfg)), 2)
        self.assertFalse(flow.confirm_add_source(trusted=False))
        self.assertTrue(flow.confirm_add_source(trusted=True))
        self.assertTrue(flow.is_source_on(flow.listed_sources[0].url))

    def test_third_party_source_signed_by_another_key_is_refused(self):
        flow = self._make_flow(override_source=self.src_dir)
        flow.open_sources(background=False)
        other = self._added_source("x", [("weather", "1.0.0")], seed_hex="77" * 32)
        flow._opener = lambda req, timeout=None: open(other / req.full_url.rsplit("/", 1)[1], "rb")
        flow.preview_listed_source(flow.listed_sources[0], background=False)
        self.assertIsNone(flow.pending_source)
        self.assertEqual(flow.source_error, TEXTS["err_source_verify"])

    def test_the_same_key_in_other_words_is_no_key_change(self):
        pub = (self.src_dir / "key.pub").read_text(encoding="utf-8")
        line = pub.splitlines()[1]
        for text in (g80card.pubkey_text_from_line(line), pub.replace("\n", "\r\n")):
            add_source(self.src_dir, pubkey_text=text, config_dir=self.cfg)
            fetch(self.src_dir, pubkey_text=text, config_dir=self.cfg)
        self.assertEqual(len(list_sources(self.cfg)), 2)
        # another key that claims the same key id is still another key
        other = g80card.pubkey_text(bytes.fromhex(OTHER_SEED_HEX), key_id=g80card.parse_pubkey(pub).key_id)
        for call in (add_source, fetch):
            with self.assertRaisesRegex(SourceError, "refusing key change"):
                call(self.src_dir, pubkey_text=other, config_dir=self.cfg)

    def test_a_missing_or_changed_list_is_only_a_line_on_the_screen(self):
        flow = self._make_flow(override_source=self.src_dir)
        lst = self.src_dir / "community.json"
        lst.write_bytes(lst.read_bytes().replace(b"Weather", b"Xeather"))
        flow.open_sources(background=False)
        self.assertIsNone(flow.listed_sources)
        self.assertEqual((flow.state, flow.listed_loading), ("sources", False))
        lst.unlink()
        flow.open_sources(background=False)
        self.assertIsNone(flow.listed_sources)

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

    # feature: card.app_order
    def test_app_order_cases_match_spec(self):
        from g80installer.flow import sort_app_order

        spec_path = Path(__file__).resolve().parents[1] / "spec" / "cases" / "app_order.json"
        doc = json.loads(spec_path.read_text(encoding="utf-8"))
        for c in doc["cases"]:
            got = sort_app_order([tuple(x) for x in c["items"]], c["order"])
            self.assertEqual(got, c["expect"], c["name"])

    def test_app_order_default_alpha_drag_persist_remove_reset(self):
        # Add an app ("Alpha") that sorts before CarPlay alphabetically.
        alpha_src = self._added_source("Sam", [("alpha", "1.0.0")])
        idx_path = alpha_src / "index.json"
        idx_data = json.loads(idx_path.read_text(encoding="utf-8"))
        idx_data["packages"][0]["name"] = "Alpha"
        raw = json.dumps(idx_data).encode("utf-8")
        seed = bytes.fromhex(OTHER_SEED_HEX)
        idx_path.write_bytes(raw)
        (alpha_src / "index.json.minisig").write_text(g80card.sign_minisig(seed, raw), encoding="utf-8")
        add_source(alpha_src, config_dir=self.cfg)

        card = make_synthetic_map_card(self.drives_root / "ORDER_SD")
        flow = self._make_flow()
        flow.next_from_welcome(background=False)
        self.assertEqual(flow.state, "card")
        self.assertEqual([o.id for o in flow.app_options], ["alpha", "carplay", "q20"])
        self.assertFalse(flow.custom_app_order)
        self.assertIsNone(flow.plan.app_order)

        # Install without dragging: no .order.json is written.
        flow.set_selected_apps(["carplay", "q20"])
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        order_file = card / "g80apps" / ".order.json"
        self.assertFalse(order_file.exists())

        # Re-inspect, drag q20 ahead of carplay, install: .order.json written and verified.
        flow.start_over()
        flow.next_from_welcome(background=False)
        self.assertEqual([o.id for o in flow.app_options], ["alpha", "carplay", "q20"])
        self.assertTrue(flow.move_app("q20", 1))
        self.assertEqual([o.id for o in flow.app_options], ["alpha", "q20", "carplay"])
        self.assertTrue(flow.custom_app_order)
        self.assertEqual(flow.plan.app_order, ["q20", "carplay"])
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        self.assertEqual(json.loads(order_file.read_text(encoding="utf-8")), {"order": ["q20", "carplay"]})

        # Re-inspect loads the saved order back, and unlisted apps follow alphabetically.
        flow.start_over()
        flow.next_from_welcome(background=False)
        self.assertTrue(flow.custom_app_order)
        self.assertEqual([o.id for o in flow.app_options], ["q20", "carplay", "alpha"])

        # Remove Apps keeps .order.json.
        self.assertTrue(flow.start_remove(background=False))
        self.assertEqual(flow.state, "done")
        self.assertEqual(json.loads(order_file.read_text(encoding="utf-8")), {"order": ["q20", "carplay"]})

        # Reset A-Z clears custom order and removes .order.json on the next install.
        flow.start_over()
        flow.next_from_welcome(background=False)
        self.assertTrue(flow.custom_app_order)
        self.assertTrue(flow.reset_app_order())
        self.assertFalse(flow.custom_app_order)
        self.assertEqual([o.id for o in flow.app_options], ["alpha", "carplay", "q20"])
        self.assertIsNone(flow.plan.app_order)
        flow.start_install(background=False)
        self.assertEqual(flow.state, "done")
        self.assertFalse(order_file.exists())

    def test_read_app_order_ignores_invalid_and_duplicates(self):
        from g80installer.recognize import read_app_order

        card = self.tmp / "ord_card"
        gdir = card / "g80apps"
        gdir.mkdir(parents=True)
        (gdir / ".order.json").write_text(
            json.dumps({"order": ["bb", "BAD!", 123, "aa", "bb", "../x"]}),
            encoding="utf-8",
        )
        self.assertEqual(read_app_order(card), ["bb", "aa"])
        (gdir / ".order.json").write_text("{not json", encoding="utf-8")
        self.assertEqual(read_app_order(card), [])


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
