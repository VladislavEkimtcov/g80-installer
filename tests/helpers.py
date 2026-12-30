"""Shared synthetic fixtures for g80-installer offline unit tests."""

import json
import os
from pathlib import Path
import sys
from typing import Any, Dict, List, Optional, Tuple

REPO_ROOT = Path(__file__).resolve().parents[1]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from g80installer._platform import find_platform_root, g80card


FALLBACK_TEST_SEED_HEX = "5a2b8c9d0e1f2a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3"
OTHER_SEED_HEX = "11223344556677889900aabbccddeeff00112233445566778899aabbccddeeff"


def load_test_seed() -> bytes:
    """Load the platform's TEST signing seed (never for real indexes)."""
    plat = find_platform_root()
    if plat is not None:
        seed_file = plat / "tests" / "vectors" / "index" / "test.seed.hex"
        if seed_file.is_file():
            for line in seed_file.read_text(encoding="utf-8").splitlines():
                line = line.strip()
                if line and not line.startswith("#"):
                    return bytes.fromhex(line)
    return bytes.fromhex(FALLBACK_TEST_SEED_HEX)


def write_synthetic_core_pkg(
    out_path: Path, shell_v: str = "1.0.2", launcher_v: str = "1.5.0"
) -> Tuple[Path, Dict[str, Any]]:
    """Build a synthetic g80.core .g80pkg in the exact layout g80card tests use."""
    app_upgrade_bytes = (
        b"#!/bin/bash\n"
        b"# G80 Apps: checked installer / restorer for synthetic test\n"
        b"echo ok\n"
    )
    payload = {
        "payload/AppUpgrade": (app_upgrade_bytes, True),
        "payload/installer/manifest.install": (
            (
                f"ACTION install\nVERSION shell {shell_v}\nVERSION launcher {launcher_v}\n"
                "SUPPORTED DH.USA.SOP.10.031 2023-07-12 2.6.37\n"
                "FILE /app/bin/AppXMData payload/AppXMData " + ("0" * 64) + "\n"
                "SELFTEST /app/bin/AppXMData --selftest\n"
                "TREE /usr_data/g80/launcher tree/launcher launcher.list\n"
            ).encode("utf-8"),
            False,
        ),
        "payload/installer/manifest.restore": (
            (
                "ACTION restore\n"
                "SUPPORTED DH.USA.SOP.10.031 2023-07-12 2.6.37\n"
                "FILE /app/bin/AppXMData payload/AppXMData " + ("0" * 64) + "\n"
                "SELFTEST /app/bin/AppXMData --selftest\n"
            ).encode("utf-8"),
            False,
        ),
        "payload/installer/manifest.stock": (
            b"ACTION stock\nSUPPORTED DH.USA.SOP.10.031 2023-07-12 2.6.37\n",
            False,
        ),
        "payload/installer/payload/AppXMData": (b"FAKE_SHELL_ELF", True),
        "payload/installer/payload/ico_home_180_sxmdata_n.png": (b"PNG_N", False),
        "payload/installer/payload/ico_home_180_sxmdata_f.png": (b"PNG_F", False),
        "payload/installer/payload/ico_home_180_sxmdata_p.png": (b"PNG_P", False),
        "payload/installer/tree/launcher/g80launcher": (b"FAKE_LAUNCHER_ELF", True),
        "payload/installer/tree/launcher/VERSION": (f"{launcher_v}\n".encode("utf-8"), False),
        "payload/installer/tree/launcher/assets/font.ttf": (b"FAKE_FONT", False),
        "payload/installer/launcher.list": (b"00000000 755 g80launcher\n", False),
        "payload/installer/guide/guide.py": (b"# fake guide\n", False),
        "payload/installer/guide/x15_guide.py": (b"# fake\n", False),
        "payload/installer/guide/x15_osd.py": (b"# fake\n", False),
        "payload/installer/guide/x15_ask.py": (b"# fake\n", False),
        "payload/installer/guide/x15_common.py": (b"# fake\n", False),
        "payload/installer/tools/qm_patch.py": (b"# fake qm_patch\n", False),
    }
    files_map = {k: g80card.sha256_bytes(v[0]) for k, v in payload.items()}
    total = sum(len(v[0]) for v in payload.values())
    meta: Dict[str, Any] = {
        "format": 1,
        "id": "g80.core",
        "name": "G80 Core",
        "version": launcher_v,
        "type": "system",
        "shell": shell_v,
        "launcher": launcher_v,
        "cars": ["DH.USA.SOP.10.031"],
        "media": ["sd", "usb"],
        "size_kb": (total + 1023) // 1024,
        "min_free_mb": 0,
        "files": files_map,
    }
    entries = [("package.json", (json.dumps(meta, sort_keys=True) + "\n").encode("utf-8"), False)]
    for k, (data, is_exec) in payload.items():
        entries.append((k, data, is_exec))

    g80card.write_reproducible_zip(out_path, entries)
    return out_path, meta


def make_tiny_app_pkg(
    work_dir: Path,
    out_pkg: Path,
    *,
    app_id: str,
    name: str,
    version: str = "1.0.0",
    media: Tuple[str, ...] = ("sd", "usb"),
    cars: Tuple[str, ...] = ("DH.USA.SOP.10.031",),
    requires_core: Optional[str] = "1.5.0",
    min_free_mb: int = 4,
) -> Dict[str, Any]:
    """Create a tiny app directory and pack it using g80card.pack_app."""
    app_dir = work_dir / app_id
    (app_dir / "bin").mkdir(parents=True, exist_ok=True)
    (app_dir / "data").mkdir(parents=True, exist_ok=True)
    app_json = {
        "id": app_id,
        "name": name,
        "version": 1,
        "exec": f"bin/{app_id}",
        "protocol": "g80app/1",
        "min_free_mb": min_free_mb,
    }
    (app_dir / "app.json").write_text(json.dumps(app_json) + "\n", encoding="utf-8")
    exe = app_dir / "bin" / app_id
    exe.write_bytes(f"#!/bin/sh\necho {app_id}\n".encode("utf-8"))
    os.chmod(exe, 0o755)
    (app_dir / "data" / "icon.png").write_bytes(b"\x89PNG\r\n\x1a\nICON")

    return g80card.pack_app(
        app_dir,
        out_pkg,
        version=version,
        media=list(media),
        cars=list(cars),
        requires_core=requires_core,
        description=f"{name} package",
    )


# signed by another key than the list itself
LISTED_EXAMPLE = {
    "name": "Sam's G80 Apps",
    "maintainer": "Sam",
    "url": "https://sam.example.invalid/my-g80-source/",
    "repo": "https://github.com/sam/g80-app-weather",
    "pubkey": g80card.pubkey_text(bytes.fromhex(OTHER_SEED_HEX)).splitlines()[1],
    "description": "Weather and a trip notebook.",
}


def write_listed_sources(source_dir: Path, entries: List[Dict[str, Any]], seed: Optional[bytes] = None) -> None:
    """community.json, signed with the source's key (spec 91 section 5)."""
    raw = (json.dumps({"format": 1, "updated": "2026-12-30T00:00:00Z", "sources": entries}, indent=2) + "\n").encode()
    sig = g80card.sign_minisig(
        seed if seed is not None else load_test_seed(), raw, trusted_comment="timestamp:1767052800 file:community.json"
    )
    (source_dir / "community.json").write_bytes(raw)
    (source_dir / "community.json.minisig").write_text(sig, encoding="utf-8")


def build_local_signed_source(
    source_dir: Path,
    *,
    seed: Optional[bytes] = None,
    shell_v: str = "1.0.2",
    launcher_v: str = "1.5.0",
) -> Dict[str, Any]:
    """Create a local signed source with core, carplay (sd), and q20 (sd, usb)."""
    source_dir.mkdir(parents=True, exist_ok=True)
    build_tmp = source_dir / "_build"
    build_tmp.mkdir(parents=True, exist_ok=True)

    core_name = f"g80.core-{launcher_v}.g80pkg"
    core_path, core_meta = write_synthetic_core_pkg(
        source_dir / core_name, shell_v=shell_v, launcher_v=launcher_v
    )
    cp_name = "carplay-1.2.0.g80pkg"
    cp_meta = make_tiny_app_pkg(
        build_tmp,
        source_dir / cp_name,
        app_id="carplay",
        name="CarPlay",
        version="1.2.0",
        media=("sd",),
        cars=("DH.USA.SOP.10.031",),
        requires_core=launcher_v,
        min_free_mb=8,
    )
    q20_name = "q20-1.1.0.g80pkg"
    q20_meta = make_tiny_app_pkg(
        build_tmp,
        source_dir / q20_name,
        app_id="q20",
        name="Twenty Questions",
        version="1.1.0",
        media=("sd", "usb"),
        cars=("DH.USA.SOP.10.031",),
        requires_core="1.4.0",
        min_free_mb=2,
    )

    def _entry(pkg_file: Path, meta: Dict[str, Any]) -> Dict[str, Any]:
        e: Dict[str, Any] = {
            "id": meta["id"],
            "name": meta["name"],
            "version": meta["version"],
            "type": meta["type"],
            "url": f"https://example.invalid/pkgs/{pkg_file.name}",
            "sha256": g80card.sha256_file(pkg_file),
            "size": pkg_file.stat().st_size,
            "cars": meta.get("cars", []),
            "media": meta.get("media", ["sd", "usb"]),
            "description": meta.get("description", ""),
        }
        if "requires" in meta:
            e["requires"] = meta["requires"]
        return e

    index_obj = {
        "format": 1,
        "name": "G80 Test Source",
        "maintainer": "Test Maintainer",
        "updated": "2026-12-14T00:00:00Z",
        "packages": [
            _entry(core_path, core_meta),
            _entry(source_dir / cp_name, cp_meta),
            _entry(source_dir / q20_name, q20_meta),
        ],
    }
    index_bytes = (json.dumps(index_obj, indent=2) + "\n").encode("utf-8")
    (source_dir / "index.json").write_bytes(index_bytes)

    use_seed = seed if seed is not None else load_test_seed()
    pub = g80card.pubkey_text(use_seed, untrusted_comment="TEST KEY - never sign a real index")
    sig = g80card.sign_minisig(use_seed, index_bytes, trusted_comment="timestamp:1765670400 file:index.json")
    (source_dir / "key.pub").write_text(pub, encoding="utf-8")
    (source_dir / "index.json.minisig").write_text(sig, encoding="utf-8")

    write_listed_sources(source_dir, [LISTED_EXAMPLE], use_seed)

    # Remove build scratch so directory mirrors a clean published folder.
    import shutil
    shutil.rmtree(build_tmp, ignore_errors=True)
    return index_obj


def make_synthetic_map_card(
    card_dir: Path,
    *,
    sw_version: str = "DH.USA.SOP.10.031",
    ver_name: str = "2017_G80_9_2_in_touch_USA.ver",
) -> Path:
    """Create a synthetic Genesis G80 map SD card root."""
    card_dir.mkdir(parents=True, exist_ok=True)
    (card_dir / "Data" / "maps").mkdir(parents=True, exist_ok=True)
    (card_dir / "Data" / "maps" / "tile.bin").write_bytes(b"OEM_MAP_DATA")
    (card_dir / "Documents" / "keep").mkdir(parents=True, exist_ok=True)
    (card_dir / "Documents" / "keep" / "save.txt").write_text("preserve me\n", encoding="utf-8")

    (card_dir / "AppUpgrade").write_bytes(b"#!/bin/sh\n# factory updater\necho oem\n")
    os.chmod(card_dir / "AppUpgrade", 0o755)
    xml_bytes = (
        '<?xml version="1.0" encoding="utf-8"?>\r\n'
        "<dhavn>\r\n"
        "\t<upgrade-mode>user</upgrade-mode>\r\n"
        "\t<build-date>2023-07-12</build-date>\r\n"
        f"\t<version>{sw_version}</version>\r\n"
        f"\t<versionCountry>{sw_version}</versionCountry>\r\n"
        "</dhavn>\r\n"
    ).encode("utf-8")
    (card_dir / ".lge.upgrade.xml").write_bytes(xml_bytes)
    (card_dir / ver_name).write_text(
        "2017_G80_9_2_in_touch_USA|.lge.upgrade.xml|1|111|222|1\n"
        "2017_G80_9_2_in_touch_USA|AppUpgrade|2|333|444|1\n",
        encoding="utf-8",
    )
    return card_dir
