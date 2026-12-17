"""Tests for sources.py (default key, TOFU pinning) and download.py (sha256/size/pkg checks)."""

import io
import json
from pathlib import Path
import shutil
import tempfile
import unittest

from tests.helpers import OTHER_SEED_HEX, build_local_signed_source
from g80installer._platform import g80card
from g80installer.download import DownloadError, get as download_get
from g80installer.sources import (
    DEFAULT_SOURCE_URL,
    SOURCE_TRUST_WARNING,
    SourceError,
    add_source,
    default_source,
    fetch,
)


class _FakeHTTPResponse:
    def __init__(self, data: bytes, content_length=None):
        self._bio = io.BytesIO(data)
        self.headers = {}
        if content_length is not None:
            self.headers["Content-Length"] = str(content_length)

    def read(self, n=-1):
        return self._bio.read(n)

    def __enter__(self):
        return self

    def __exit__(self, *args):
        return False


class TestSourcesAndDownload(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="g80inst_src_"))
        self.cfg = self.tmp / "cfg"
        self.cache = self.tmp / "cache"
        self.src_dir = self.tmp / "src"
        self.index = build_local_signed_source(self.src_dir)

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_default_source_placeholder_fails_and_warning_constant_present(self):
        self.assertEqual(
            SOURCE_TRUST_WARNING,
            "Apps from this source can change anything in your car. Only add sources you trust.",
        )
        ds = default_source()
        self.assertEqual(ds.url, DEFAULT_SOURCE_URL)
        self.assertIsNone(ds.pubkey_text)
        with self.assertRaises(SourceError) as ctx:
            fetch(ds, config_dir=self.cfg)
        self.assertIn("the default source has no key yet", str(ctx.exception))

    def test_local_and_file_url_fetch_and_tofu_refuses_second_key(self):
        # First fetch via file:// pins the key in cfg/sources.json.
        parsed = fetch(self.src_dir.as_uri(), config_dir=self.cfg)
        self.assertEqual(parsed["name"], "G80 Test Source")
        self.assertEqual(len(parsed["packages"]), 3)

        # Re-sign index.json with a DIFFERENT key and even swap key.pub in the folder.
        other_seed = bytes.fromhex(OTHER_SEED_HEX)
        idx_bytes = (self.src_dir / "index.json").read_bytes()
        (self.src_dir / "key.pub").write_text(g80card.pubkey_text(other_seed), encoding="utf-8")
        (self.src_dir / "index.json.minisig").write_text(
            g80card.sign_minisig(other_seed, idx_bytes), encoding="utf-8"
        )

        # TOFU pinned the original key, so the second key MUST be refused.
        with self.assertRaises(SourceError):
            fetch(self.src_dir.as_uri(), config_dir=self.cfg)

    def test_default_source_spelling_and_case_insensitive_hosts(self):
        from g80installer.sources import DEFAULT_SOURCE_URL, SourceError, add_source, is_default_source, source_key
        self.assertEqual(DEFAULT_SOURCE_URL, "https://VladislavEkimtcov.github.io/g80-source/")
        self.assertTrue(is_default_source("https://VladislavEkimtcov.github.io/g80-source"))
        self.assertTrue(is_default_source("https://VladislavEkimtcov.github.io/g80-source/index.json"))
        # host names ignore case, paths do not
        self.assertEqual(source_key("https://Example.GitHub.io/My-Source"), source_key("https://example.github.io/My-Source/"))
        self.assertNotEqual(source_key("https://example.github.io/My-Source/"), source_key("https://example.github.io/my-source/"))
        with self.assertRaises(SourceError):
            add_source("https://VladislavEkimtcov.github.io/g80-source/index.json", pubkey_text="x", config_dir=self.tmp)

    def test_add_source_refuses_different_key_for_existing_url(self):
        src = add_source(self.src_dir, config_dir=self.cfg)
        self.assertTrue(src.pinned)

        other_pub = g80card.pubkey_text(bytes.fromhex(OTHER_SEED_HEX))
        with self.assertRaises(SourceError):
            add_source(self.src_dir, pubkey_text=other_pub, config_dir=self.cfg)

    def test_download_verifies_and_caches_and_rejects_mismatches(self):
        cp_entry = next(p for p in self.index["packages"] if p["id"] == "carplay")
        pkg_bytes = (self.src_dir / "carplay-1.2.0.g80pkg").read_bytes()

        # Successful HTTP download via fake opener + cache reuse.
        calls = []

        def ok_opener(req, timeout=30):
            calls.append(req.full_url)
            return _FakeHTTPResponse(pkg_bytes, content_length=len(pkg_bytes))

        got_path = download_get(cp_entry, self.cache, opener=ok_opener)
        self.assertTrue(got_path.is_file())
        self.assertEqual(got_path.name, f"{cp_entry['sha256']}.g80pkg")
        self.assertEqual(len(calls), 1)

        # Cached hit does not call opener again.
        got_again = download_get(cp_entry, self.cache, opener=ok_opener)
        self.assertEqual(got_again, got_path)
        self.assertEqual(len(calls), 1)

        # Size mismatch refused.
        bad_size = dict(cp_entry, size=cp_entry["size"] + 5)
        with self.assertRaises(DownloadError):
            download_get(bad_size, self.tmp / "cache2", opener=ok_opener)

        # Sha256 mismatch refused.
        bad_sha = dict(cp_entry, sha256="f" * 64)
        with self.assertRaises(DownloadError):
            download_get(bad_sha, self.tmp / "cache3", opener=ok_opener)

        # Stream exceeding size + 1 MB cap refused.
        oversized = b"X" * (cp_entry["size"] + 1024 * 1024 + 10)
        with self.assertRaises(DownloadError):
            download_get(
                cp_entry,
                self.tmp / "cache4",
                opener=lambda req, timeout=30: _FakeHTTPResponse(oversized),
            )

        # package.json id mismatch refused even if size/sha match the tampered entry.
        wrong_id = dict(cp_entry, id="q20")
        with self.assertRaises(DownloadError):
            download_get(wrong_id, self.tmp / "cache5", opener=ok_opener)


if __name__ == "__main__":
    unittest.main()
