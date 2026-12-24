"""Tests for plan.py, apply.py (+ verify tamper catch), and cli.py end-to-end."""

from dataclasses import replace
import io
import json
import os
from pathlib import Path
import shutil
import tempfile
import unittest
from unittest.mock import patch
import zipfile

from tests.helpers import build_local_signed_source, make_synthetic_map_card
from g80installer._platform import g80card
from g80installer.apply import ApplyError, apply, verify_written_files
from g80installer.cli import main as cli_main
from g80installer.plan import make_plan, non_map_media_warning
from g80installer.recognize import CarReport, inspect
from g80installer.texts import t


class TestPlanApplyAndCLI(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="g80inst_e2e_"))
        self.cfg = self.tmp / "cfg"
        self.src_dir = self.tmp / "source"
        self.index = build_local_signed_source(self.src_dir)
        self.core_entry = next(p for p in self.index["packages"] if p["id"] == "g80.core")
        self.cp_entry = next(p for p in self.index["packages"] if p["id"] == "carplay")
        self.q20_entry = next(p for p in self.index["packages"] if p["id"] == "q20")
        self.core_pkg = self.src_dir / "g80.core-1.5.0.g80pkg"
        self.cp_pkg = self.src_dir / "carplay-1.2.0.g80pkg"
        self.q20_pkg = self.src_dir / "q20-1.1.0.g80pkg"

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_plan_rules_usb_blocker_version_warning_arm_when_needed_and_free_space(self):
        # 1. SD-only CarPlay is allowed on non-map targets with a media-kind warning (never blocked).
        usb_dir = self.tmp / "usb_stick"
        usb_dir.mkdir()
        usb_info = inspect(usb_dir)
        plan_sd_cp = make_plan(usb_info, [self.cp_entry], self.core_entry, drive_kind_hint="sd")
        self.assertEqual(plan_sd_cp.blockers, [])
        self.assertIn(t("card_sd_note"), plan_sd_cp.warnings)
        self.assertEqual(non_map_media_warning("sd"), t("card_sd_note"))

        plan_usb_cp = make_plan(usb_info, [self.cp_entry], self.core_entry, drive_kind_hint="usb")
        self.assertEqual(plan_usb_cp.blockers, [])
        self.assertIn(t("card_usb_note"), plan_usb_cp.warnings)

        plan_unknown_cp = make_plan(usb_info, [self.cp_entry], self.core_entry)
        self.assertEqual(plan_unknown_cp.blockers, [])
        self.assertIn(t("card_other_media_note"), plan_unknown_cp.warnings)

        plan_usb_q20 = make_plan(usb_info, [self.q20_entry], self.core_entry, drive_kind_hint="usb")
        self.assertEqual(plan_usb_q20.blockers, [])
        self.assertEqual(plan_usb_q20.arm_action, "install")

        # 2. Car software version not in package's cars -> warning, NOT blocker.
        map_other = make_synthetic_map_card(
            self.tmp / "map_other", sw_version="DH.USA.SOP.10.099"
        )
        info_other = inspect(map_other)
        plan_warn = make_plan(info_other, [self.cp_entry, self.q20_entry], self.core_entry)
        self.assertEqual(plan_warn.blockers, [])
        self.assertTrue(any("10.099" in w and "most likely work" in w for w in plan_warn.warnings))

        # 3. Arm ONLY when needed:
        # 3a. Car report already has 1.5.0 -> arm_action is None.
        info_car_uptodate = replace(
            info_other,
            car_report=CarReport(
                folder="g80probe/install_20261214_010000_1",
                result_code="installed",
                result_text="INSTALLED",
                shell_version="1.0.2",
                launcher_version="1.5.0",
                status="installed",
            ),
        )
        plan_no_arm = make_plan(info_car_uptodate, [self.q20_entry], self.core_entry)
        self.assertIsNone(plan_no_arm.arm_action)
        self.assertEqual(plan_no_arm.blockers, [])

        # 3b. Car report says older (1.4.0) -> arm_action is "install".
        info_car_older = replace(
            info_other,
            car_report=CarReport(
                folder="g80probe/install_20261214_010000_1",
                result_code="installed",
                result_text="INSTALLED",
                shell_version="1.0.1",
                launcher_version="1.4.0",
                status="installed",
            ),
        )
        plan_upgrade = make_plan(info_car_older, [self.q20_entry], self.core_entry)
        self.assertEqual(plan_upgrade.arm_action, "install")

        # 3c. Card already armed with 1.5.0 -> arm_action is None (keep existing arm).
        info_already_armed = replace(
            info_car_older,
            card_state="armed",
            action="install",
            armed_shell_version="1.0.2",
            armed_launcher_version="1.5.0",
        )
        plan_keep_armed = make_plan(info_already_armed, [self.q20_entry], self.core_entry)
        self.assertIsNone(plan_keep_armed.arm_action)

        # 4. Unselected existing apps are noted as removed (g80apps/ replaced as a whole).
        info_with_old_app = replace(info_car_uptodate, apps=["carplay", "durak"])
        plan_replace = make_plan(info_with_old_app, [self.q20_entry], self.core_entry)
        joined = "\n".join(plan_replace.summary_lines)
        self.assertIn("g80apps/ is replaced as a whole", joined)
        self.assertIn("durak", joined)

        # 5. Free space check with min_free_mb and size_kb.
        cp_big = dict(self.cp_entry, size_kb=512, min_free_mb=10)
        low_space = replace(info_car_uptodate, free_bytes=5 * 1024 * 1024)
        plan_nospace = make_plan(low_space, [cp_big], self.core_entry)
        self.assertTrue(any("Not enough free space" in b for b in plan_nospace.blockers))

        # 6. requires.core check against core that will be on the car.
        future_app = dict(self.q20_entry, requires={"core": ">=2.0.0"})
        plan_bad_core = make_plan(info_car_uptodate, [future_app], self.core_entry)
        self.assertTrue(any("requires core >=2.0.0" in b for b in plan_bad_core.blockers))

    def test_apply_verify_and_byte_flip_detection(self):
        card = make_synthetic_map_card(self.tmp / "apply_card")
        # Plant AppleDouble files to confirm cleanup.
        (card / "._DS_Store_fake").write_bytes(b"junk")
        (card / "g80apps" / "old_app").mkdir(parents=True)
        (card / "g80apps" / "old_app" / "._stale").write_bytes(b"junk")

        info = inspect(card)
        plan = make_plan(info, [self.cp_entry, self.q20_entry], self.core_entry)
        report = apply(
            plan,
            card,
            pkg_paths={"carplay": self.cp_pkg, "q20": self.q20_pkg},
            core_path=self.core_pkg,
            config_dir=self.cfg,
        )
        self.assertEqual(report.apps, ["carplay", "q20"])
        self.assertEqual(report.arm_action, "install")
        self.assertGreater(report.verified_files, 10)
        self.assertFalse((card / "._DS_Store_fake").exists())
        self.assertTrue((self.cfg / "installer.log").is_file())
        self.assertEqual(
            (card / "Documents" / "keep" / "save.txt").read_text(encoding="utf-8"),
            "preserve me\n",
        )

        # Flip one byte in an installed app file and verify it is caught!
        target_bin = card / "g80apps" / "carplay" / "bin" / "carplay"
        orig_bytes = bytearray(target_bin.read_bytes())
        orig_bytes[0] ^= 0xFF
        target_bin.write_bytes(bytes(orig_bytes))

        with self.assertRaises(ApplyError):
            verify_written_files(
                card,
                [self.cp_pkg, self.q20_pkg],
                core_path=self.core_pkg,
                arm_action="install",
            )

        # Restore app file and flip a byte in .installer payload; verify must catch it too.
        orig_bytes[0] ^= 0xFF
        target_bin.write_bytes(bytes(orig_bytes))
        inst_shell = card / "g80apps" / ".installer" / "payload" / "AppXMData"
        shell_bytes = bytearray(inst_shell.read_bytes())
        shell_bytes[0] ^= 0xFF
        inst_shell.write_bytes(bytes(shell_bytes))

        with self.assertRaises(ApplyError):
            verify_written_files(
                card,
                [self.cp_pkg, self.q20_pkg],
                core_path=self.core_pkg,
                arm_action="install",
            )

    def test_locked_card_is_a_write_error_with_the_lock_switch_hint(self):
        # A card with its lock switch on: the system refuses every write (EROFS on macOS and Linux,
        # ERROR_WRITE_PROTECT on Windows). That must reach the person as err_write, not "something unexpected".
        import errno
        from g80installer.flow import _map_exception_message
        from g80installer.texts import t

        card = make_synthetic_map_card(self.tmp / "locked_card")
        plan = make_plan(inspect(card), [self.q20_entry], self.core_entry)
        locked = OSError(errno.EROFS, "Read-only file system", str(card / "g80apps.new"))
        with patch.object(g80card, "install_card", side_effect=locked):
            with self.assertRaises(ApplyError) as ctx:
                apply(plan, card, pkg_paths={"q20": self.q20_pkg}, core_path=self.core_pkg, config_dir=self.cfg)
        self.assertIn("could not write to the card", str(ctx.exception))
        self.assertEqual(_map_exception_message(ctx.exception), t("err_write"))
        self.assertIn("lock switch", t("err_write"))

    def test_card_that_reads_back_wrong_is_a_verify_error(self):
        # card.copy_first: a file that does not read back what was written (a failing card or reader) reaches
        # the person as err_verify, the same as in the Mac and Windows apps.
        from g80installer.flow import _map_exception_message
        from g80installer.texts import t

        card = make_synthetic_map_card(self.tmp / "rotten_card")
        plan = make_plan(inspect(card), [self.q20_entry], self.core_entry)
        rotten = g80card.ReadBackError(card / "g80apps", "is not what was written (q20/app.json differs)")
        with patch.object(g80card, "install_card", side_effect=rotten):
            with self.assertRaises(ApplyError) as ctx:
                apply(plan, card, pkg_paths={"q20": self.q20_pkg}, core_path=self.core_pkg, config_dir=self.cfg)
        self.assertTrue(str(ctx.exception).startswith("verification failed: "))
        self.assertEqual(_map_exception_message(ctx.exception), t("err_verify"))

    def test_cli_sources_available_inspect(self):
        card = make_synthetic_map_card(self.tmp / "insp_card")
        out = io.StringIO()
        with patch("sys.stdout", out):
            rc_i = cli_main(["inspect", str(card)], config_dir=self.cfg)
        self.assertEqual(rc_i, 0)
        self.assertIn("Kind: map_card (medium: sd)", out.getvalue())

        out_add = io.StringIO()
        with patch("sys.stdout", out_add):
            rc_a = cli_main(
                ["sources", "add", str(self.src_dir), "--yes"], config_dir=self.cfg
            )
        self.assertEqual(rc_a, 0)
        self.assertIn("Added source G80 Test Source", out_add.getvalue())

        out_list = io.StringIO()
        with patch("sys.stdout", out_list):
            rc_l = cli_main(["sources"], config_dir=self.cfg)
        self.assertEqual(rc_l, 0)
        self.assertIn("G80 Test Source", out_list.getvalue())

        out_avail = io.StringIO()
        with patch("sys.stdout", out_avail):
            rc_av = cli_main(
                ["available", "--source", str(self.src_dir)], config_dir=self.cfg
            )
        self.assertEqual(rc_av, 0)
        self.assertIn("carplay", out_avail.getvalue())
        self.assertIn("q20", out_avail.getvalue())

        out_rm = io.StringIO()
        with patch("sys.stdout", out_rm):
            rc_r = cli_main(["sources", "remove", str(self.src_dir)], config_dir=self.cfg)
        self.assertEqual(rc_r, 0)

    def test_cli_install_remove_report_end_to_end(self):
        card = make_synthetic_map_card(self.tmp / "cli_card")
        probe_rep = card / "g80probe" / "check_20261214_090000_7"
        probe_rep.mkdir(parents=True)
        (probe_rep / "REPORT.txt").write_text("RESULT: CHECK ONLY\n", encoding="utf-8")

        out = io.StringIO()
        err = io.StringIO()
        with patch("sys.stdout", out), patch("sys.stderr", err):
            rc = cli_main(
                [
                    "install",
                    str(card),
                    "--local",
                    str(self.src_dir),
                    "carplay",
                    "q20",
                    "--no-eject",
                    "--yes",
                ],
                config_dir=self.cfg,
            )
        self.assertEqual(rc, 0, err.getvalue())
        self.assertIn("Verified", out.getvalue())
        self.assertEqual(g80card.card_state(card)["apps"], ["carplay", "q20"])
        self.assertEqual(g80card.card_state(card)["state"], "armed")
        self.assertEqual(g80card.card_state(card)["action"], "install")

        # Interactive decline without --yes makes no change.
        with patch("sys.stdin", io.StringIO("n\n")), patch("sys.stdout", io.StringIO()):
            rc_decline = cli_main(
                ["remove", str(card), "--local", str(self.src_dir), "--no-eject"],
                config_dir=self.cfg,
            )
        self.assertEqual(rc_decline, 1)
        self.assertEqual(g80card.card_state(card)["action"], "install")

        # Remove from my car (--yes) arms restore and keeps current apps.
        out_rm = io.StringIO()
        err_rm = io.StringIO()
        with patch("sys.stdout", out_rm), patch("sys.stderr", err_rm):
            rc_rm = cli_main(
                [
                    "remove",
                    str(card),
                    "--local",
                    str(self.src_dir),
                    "--no-eject",
                    "--yes",
                ],
                config_dir=self.cfg,
            )
        self.assertEqual(rc_rm, 0, err_rm.getvalue())
        st_after_rm = g80card.card_state(card)
        self.assertEqual(st_after_rm["state"], "armed")
        self.assertEqual(st_after_rm["action"], "restore")
        self.assertEqual(st_after_rm["apps"], ["carplay", "q20"])

        # Report command zips installer.log + g80probe/.
        rep_zip = self.tmp / "support_report.zip"
        with patch("sys.stdout", io.StringIO()):
            rc_rep = cli_main(["report", str(card), str(rep_zip)], config_dir=self.cfg)
        self.assertEqual(rc_rep, 0)
        with zipfile.ZipFile(rep_zip, "r") as zf:
            names = set(zf.namelist())
            self.assertIn("installer_log/installer.log", names)
            self.assertIn("g80probe/check_20261214_090000_7/REPORT.txt", names)

    def test_cli_version_and_gui_flag_shortcut(self):
        from g80installer import __version__

        out = io.StringIO()
        with patch("sys.stdout", out):
            with self.assertRaises(SystemExit) as ctx:
                cli_main(["--version"], config_dir=self.cfg)
        self.assertEqual(ctx.exception.code, 0)
        self.assertIn(__version__, out.getvalue())

        try:
            import g80installer.gui  # noqa: F401  (needs tkinter)
        except ImportError as exc:
            self.skipTest("no tkinter in this Python (%s)" % exc)
        with patch("g80installer.gui.run_gui", return_value=0) as mock_gui:
            rc = cli_main(
                ["--fake-drives", str(self.tmp), "--source", str(self.src_dir)],
                config_dir=self.cfg,
            )
        self.assertEqual(rc, 0)
        mock_gui.assert_called_once_with(
            fake_drives_dir=str(self.tmp),
            source=str(self.src_dir),
            config_dir=self.cfg,
        )


if __name__ == "__main__":
    unittest.main()
