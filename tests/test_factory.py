"""The factory update block (card.factory_block): on, off, through an install, and after a cut."""

import contextlib
import io
from pathlib import Path
import re
import shutil
import tempfile
import unittest
from unittest import mock

from g80installer import cli, factory
from g80installer._platform import g80card
from g80installer.apply import ApplyError, apply
from g80installer.factory import BACKUP, XML, block, factory_update, unblock
from g80installer.plan import make_plan
from g80installer.recognize import inspect

from tests.helpers import build_local_signed_source, make_synthetic_map_card


def version(path):
    return re.search(r"<version>([^<]+)</version>", Path(path).read_text(encoding="utf-8")).group(1)


def tree(root):
    return {p.relative_to(root).as_posix(): p.read_bytes() for p in Path(root).rglob("*") if p.is_file()}


class FactoryBlockTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="g80fac_"))
        self.addCleanup(shutil.rmtree, self.tmp, True)
        self.card = make_synthetic_map_card(self.tmp / "card")
        self.xml = (self.card / XML).read_bytes()
        self.src = self.tmp / "src"
        build_local_signed_source(self.src)
        self.core = next(self.src.glob("g80.core-*.g80pkg"))
        self.q20 = next(self.src.glob("q20-*.g80pkg"))
        self.stash = self.card / "g80apps" / ".installer" / "stash"
        self.state = self.card / "g80apps" / ".installer" / "STATE"

    def run_plan(self, action="install", choice=None):
        def entry(p):
            return dict(g80card.read_package(p), size=p.stat().st_size)

        info = inspect(self.card)
        plan = make_plan(info, [entry(self.q20)] if action == "install" else [], entry(self.core),
                         action=action, block_factory=choice)
        return apply(plan, self.card, pkg_paths={"q20": self.q20},
                     core_path=self.core if plan.arm_action else None, config_dir=self.tmp / "cfg")

    def car_disarms(self):
        """What the car's installer does after a good run: checks the stash against STATE, puts it back."""
        for line in self.state.read_text().splitlines():
            p = line.split()
            if p and p[0] == "stash":
                self.assertEqual(g80card.sha256_file(self.stash / p[1]), p[2], "the car would refuse this stash")
                shutil.move(self.stash / p[1], self.card / p[1])
        self.state.write_text(self.state.read_text().replace("state armed", "state disarmed"))

    def test_block_and_unblock_are_byte_exact(self):
        before = tree(self.card)
        self.assertEqual(factory_update(self.card), "open")
        block(self.card)
        self.assertEqual(version(self.card / XML), "DH.USA.SOP.10.000")
        self.assertIn(b"<build-date>2000-01-01<", (self.card / XML).read_bytes())
        info = inspect(self.card)
        self.assertEqual((info.factory_update, info.card_sw_version), ("blocked", "DH.USA.SOP.10.031"))
        once = tree(self.card)
        self.assertEqual({k for k in once if once[k] != before.get(k)}, {XML, BACKUP})
        block(self.card)
        self.assertEqual(tree(self.card), once, "blocking twice changes nothing")
        unblock(self.card)
        self.assertEqual(tree(self.card), before)

    def test_install_on_a_blocked_card_still_offers_our_update_and_stays_blocked_after_the_car(self):
        block(self.card)
        self.assertEqual(self.run_plan().state["state"], "armed")
        self.assertEqual(version(self.card / XML), "DH.USA.SOP.10.032", "our offer is newer than the car")
        self.assertEqual(version(self.stash / XML), "DH.USA.SOP.10.000")
        self.assertEqual(inspect(self.card).card_sw_version, "DH.USA.SOP.10.031")
        self.run_plan("restore")                      # armed again over the blocked stash
        self.assertEqual(version(self.card / XML), "DH.USA.SOP.10.032")
        self.car_disarms()
        self.assertEqual(factory_update(self.card), "blocked")
        self.run_plan()                               # and a first arm once more
        self.assertEqual(version(self.card / XML), "DH.USA.SOP.10.032")

    def test_the_choice_turns_it_on_and_off(self):
        self.run_plan(choice=True)
        self.assertEqual(factory_update(self.card), "blocked")
        self.run_plan(choice=False)
        self.assertEqual(factory_update(self.card), "open")
        self.assertFalse((self.card / BACKUP).exists())
        self.car_disarms()
        self.assertEqual((self.card / XML).read_bytes(), self.xml)

    def test_a_cut_between_the_stash_and_STATE_is_mended(self):
        for start, change in ((False, block), (True, unblock)):
            self.run_plan(choice=start)
            with mock.patch.object(factory, "_set_stash_hash", side_effect=OSError("power cut")):
                with self.assertRaises(OSError):
                    change(self.card)
            self.run_plan(choice=True)
            self.assertEqual(version(self.card / XML), "DH.USA.SOP.10.032")
            self.assertEqual(factory_update(self.card), "blocked")
            self.car_disarms()

    def test_a_failed_install_leaves_the_block_on(self):
        block(self.card)
        with mock.patch.object(g80card, "install_card", side_effect=g80card.CardError("no")):
            with self.assertRaises(ApplyError):
                self.run_plan()
        self.assertEqual(factory_update(self.card), "blocked")

    def test_lost_original_is_refused_and_nothing_is_changed(self):
        block(self.card)
        (self.card / BACKUP).unlink()
        before = tree(self.card)
        with self.assertRaises(ApplyError):
            self.run_plan()
        self.assertEqual(tree(self.card), before)

    def test_a_card_without_an_update_has_nothing_to_block(self):
        (self.card / XML).unlink()
        self.assertEqual(factory_update(self.card), "none")
        self.assertEqual(block(self.card), [])
        self.run_plan(choice=True)                    # our own offer is not the card's: never blocked
        self.assertEqual(factory_update(self.card), "none")
        self.assertRegex(version(self.card / XML), r"\.032$")

    def test_command_line(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(out):
            self.assertEqual(cli.main(["factory-update", str(self.card), "block"], config_dir=self.tmp), 0)
            self.assertEqual(factory_update(self.card), "blocked")
            self.assertEqual(cli.main(["factory-update", str(self.card), "allow"], config_dir=self.tmp), 0)
        self.assertEqual((self.card / XML).read_bytes(), self.xml)


if __name__ == "__main__":
    unittest.main()
