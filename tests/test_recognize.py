"""Tests for card and USB recognition (recognize.py)."""

import os
from pathlib import Path
import shutil
import tempfile
import unittest

from tests.helpers import make_synthetic_map_card, make_tiny_app_pkg, write_synthetic_core_pkg
from g80installer._platform import g80card
from g80installer.recognize import inspect


class TestRecognize(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="g80inst_rec_"))

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_map_card_stock_and_armed_uses_stashed_xml(self):
        card = make_synthetic_map_card(self.tmp / "map", sw_version="DH.USA.SOP.10.031")
        info = inspect(card)
        self.assertEqual(info.kind, "map_card")
        self.assertEqual(info.medium, "sd")
        self.assertEqual(info.card_sw_version, "DH.USA.SOP.10.031")
        self.assertEqual(info.card_state, "none")
        self.assertEqual(info.problems, [])

        core_pkg, _ = write_synthetic_core_pkg(self.tmp / "core.g80pkg")
        app_pkg = self.tmp / "q20.g80pkg"
        make_tiny_app_pkg(self.tmp / "app_src", app_pkg, app_id="q20", name="Q20")

        g80card.install_card(card, core_pkg=core_pkg, arm="install", app_pkgs=[app_pkg])
        # Root XML was bumped to 10.032, but inspect() must read stashed 10.031.
        root_xml_text = (card / ".lge.upgrade.xml").read_text(encoding="utf-8")
        self.assertIn("DH.USA.SOP.10.032", root_xml_text)

        armed_info = inspect(card)
        self.assertEqual(armed_info.kind, "map_card")
        self.assertEqual(armed_info.medium, "sd")
        self.assertEqual(armed_info.card_state, "armed")
        self.assertEqual(armed_info.action, "install")
        self.assertEqual(armed_info.apps, ["q20"])
        self.assertEqual(armed_info.card_sw_version, "DH.USA.SOP.10.031")
        self.assertEqual(armed_info.armed_shell_version, "1.0.2")
        self.assertEqual(armed_info.armed_launcher_version, "1.5.0")

    def test_half_disarmed_card_flagged_needs_rearm(self):
        card = make_synthetic_map_card(self.tmp / "half", sw_version="DH.USA.SOP.10.031")
        core_pkg, _ = write_synthetic_core_pkg(self.tmp / "core.g80pkg")
        g80card.install_card(card, core_pkg=core_pkg, arm="install")

        # Simulate power cut after disarm step 1: .lge.upgrade.xml moved back to root, STATE=disarming.
        stash_xml = card / "g80apps" / ".installer" / "stash" / ".lge.upgrade.xml"
        os.replace(stash_xml, card / ".lge.upgrade.xml")
        state_p = card / "g80apps" / ".installer" / "STATE"
        state_p.write_text(
            state_p.read_text(encoding="utf-8").replace("state armed", "state disarming", 1),
            encoding="utf-8",
        )

        info = inspect(card)
        self.assertEqual(info.kind, "map_card")
        self.assertEqual(info.card_state, "disarming")
        self.assertEqual(info.card_sw_version, "DH.USA.SOP.10.031")
        self.assertTrue(any("needs a re-arm" in p for p in info.problems), info.problems)

    def test_apps_card_blank_and_magic(self):
        apps_card = self.tmp / "usb_apps"
        (apps_card / "g80apps" / "durak").mkdir(parents=True)
        info_apps = inspect(apps_card)
        self.assertEqual(info_apps.kind, "apps_card")
        self.assertEqual(info_apps.medium, "usb")
        self.assertEqual(info_apps.apps, ["durak"])

        # G80 Map Trimmer leaves out every update file: still a map card, also with apps on it
        trimmed = self.tmp / "trimmed"
        (trimmed / "Bin").mkdir(parents=True)
        (trimmed / "Bin" / "AppNavi").write_bytes(b"map program")
        info_trimmed = inspect(trimmed)
        self.assertEqual((info_trimmed.kind, info_trimmed.medium), ("map_card", "sd"))
        self.assertIsNone(info_trimmed.card_sw_version)
        self.assertEqual(info_trimmed.problems, [])
        (trimmed / "g80apps" / "durak").mkdir(parents=True)
        self.assertEqual(inspect(trimmed).kind, "map_card")

        blank = self.tmp / "blank"
        blank.mkdir()
        info_blank = inspect(blank)
        self.assertEqual(info_blank.kind, "blank")
        self.assertEqual(info_blank.medium, "usb")

        magic1 = self.tmp / "magic1"
        magic1.mkdir()
        (magic1 / "AppUpgrade.oem").write_bytes(b"oem")
        info_m1 = inspect(magic1)
        self.assertEqual(info_m1.kind, "magic")
        self.assertTrue(any("refused" in p for p in info_m1.problems))

        magic2 = self.tmp / "magic2"
        (magic2 / "g80mod").mkdir(parents=True)
        (magic2 / "g80mod" / "oem_stock").write_bytes(b"1")
        info_m2 = inspect(magic2)
        self.assertEqual(info_m2.kind, "magic")

    def test_newest_c5_car_report_parsing(self):
        card = make_synthetic_map_card(self.tmp / "rep_card")
        old_rep = card / "g80probe" / "install_20261201_100000_10"
        old_rep.mkdir(parents=True)
        (old_rep / "REPORT.txt").write_text(
            "  PASS  this card installs shell 1.0.0, launcher 1.4.0\n"
            "        on this unit: shell none, launcher none\n"
            "RESULT: INSTALLED: Apps is running; the card is disarmed\n",
            encoding="utf-8",
        )
        (old_rep / "RESULT_CODE").write_text("installed\n", encoding="utf-8")

        new_rep = card / "g80probe" / "install_20261214_120000_22"
        new_rep.mkdir(parents=True)
        (new_rep / "REPORT.txt").write_text(
            "  PASS  this card installs shell 1.0.2, launcher 1.5.0\n"
            "        on this unit: shell 1.0.0, launcher 1.4.0\n"
            "RESULT: INSTALLED: Apps is running; the card is disarmed\n",
            encoding="utf-8",
        )
        (new_rep / "RESULT_CODE").write_text("installed\n", encoding="utf-8")

        info = inspect(card)
        assert info.car_report is not None
        self.assertEqual(info.car_report.folder, "g80probe/install_20261214_120000_22")
        self.assertEqual(info.car_report.status, "installed")
        self.assertEqual(info.car_report.shell_version, "1.0.2")
        self.assertEqual(info.car_report.launcher_version, "1.5.0")
        self.assertEqual(info.car_report.result_code, "installed")


if __name__ == "__main__":
    unittest.main()
