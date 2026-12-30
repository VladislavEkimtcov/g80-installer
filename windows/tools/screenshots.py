"""Screenshots of every screen of the Windows app into docs/screens/windows/ (run on Windows, after build.cmd).

The same fixtures as the reference's tools/screenshots.py and mac/tools/screenshots.sh: a synthetic map card, a
USB stick, a magic card, an older card with updates waiting, a local signed TEST source and a second source to
preview. Developer tool: the fixtures come from the Python test helpers.

    python windows\\tools\\screenshots.py [path\\to\\G80-Apps-Windows.exe]
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import uuid
from pathlib import Path

repo = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(repo))
os.environ["G80_DEFAULT_PUBKEY_FILE"] = str(repo / "tests" / "fixtures" / "default_placeholder.pub")

from g80installer.flow import Flow, list_fake_drives, make_fake_eject  # noqa: E402
from g80installer.sources import add_source  # noqa: E402
from tests.helpers import OTHER_SEED_HEX, build_local_signed_source, make_synthetic_map_card  # noqa: E402

exe = Path(sys.argv[1]) if len(sys.argv) > 1 else repo / "build" / "windows" / "G80-Apps-Windows.exe"
out = repo / "docs" / "screens" / "windows"

# short and anonymous: the Sources screen shows this path (a folder under %TEMP% would show the account name)
tmp = Path(os.environ.get("SystemDrive", "C:") + "\\") / ("g80-screens-" + uuid.uuid4().hex[:4])
try:
    tmp.mkdir()
except OSError:
    tmp = Path(tempfile.mkdtemp(prefix="g80-screens-"))
    print("note: the Sources screenshot shows %s" % tmp)
try:
    build_local_signed_source(tmp / "source")
    add_source(tmp / "source", config_dir=tmp / "cfg")
    build_local_signed_source(tmp / "extra_source", seed=bytes.fromhex(OTHER_SEED_HEX))
    make_synthetic_map_card(tmp / "drives" / "GENESIS_SD", sw_version="DH.USA.SOP.10.099")
    magic = make_synthetic_map_card(tmp / "drives" / "MAGIC_SD")
    (magic / "AppUpgrade.oem").write_bytes(b"oem")
    (tmp / "drives" / "USB_STICK").mkdir()

    # OLD_SD: a card this installer wrote earlier, since run by the car, now behind (as the Mac script makes it)
    side = tmp / "side"
    old = make_synthetic_map_card(side / "OLD_SD")
    f = Flow(config_dir=tmp / "cfg_side", list_drives_fn=lambda: list_fake_drives(side),
             eject_fn=make_fake_eject(config_dir=tmp / "cfg_side"), override_source=tmp / "source")
    f.next_from_welcome(background=False)
    f.set_selected_apps(["carplay", "q20"])
    f.start_install(background=False)
    assert f.state == "done", (f.state, f.error_message)
    inst = old / "g80apps" / ".installer"
    for p in (inst / "stash").iterdir():
        shutil.copyfile(p, old / p.name)
    st = inst / "STATE"
    st.write_text(st.read_text().replace("state armed", "state disarmed"))
    rec = old / "g80apps" / "carplay" / ".package.json"
    m = json.loads(rec.read_text())
    m["version"] = "1.1.0"
    rec.write_text(json.dumps(m))
    rep = old / "g80probe" / "install_20261214_100000_1"
    rep.mkdir(parents=True)
    (rep / "RESULT_CODE").write_text("installed\n")
    (rep / "REPORT.txt").write_text("this card installs shell 1.0.2, launcher 1.4.0\n")
    shutil.move(str(old), str(tmp / "drives" / "OLD_SD"))

    if out.exists():
        shutil.rmtree(out)
    out.mkdir(parents=True)
    rc = subprocess.call([str(exe), "--fake-drives", str(tmp / "drives"), "--config-dir", str(tmp / "cfg"), "--source", str(tmp / "source"),
                          "--tour-extra-source", str(tmp / "extra_source"), "--today", "2026-12-14",
                          "--screenshot-tour", str(out)])
    print("\n".join(sorted(p.name for p in out.glob("*.png"))))
    sys.exit(rc)
finally:
    shutil.rmtree(tmp, ignore_errors=True)
