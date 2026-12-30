#!/bin/bash
# Screenshots of every screen of the native app into docs/screens/mac/ (the same fixtures as the
# reference's tools/screenshots.py: a synthetic map card, a USB stick, a magic card, a local signed TEST
# source, and a second source to preview). Developer tool: the fixtures come from the Python test helpers.
#
#   mac/tools/screenshots.sh [app]     default app: build/mac/G80 Apps.app (mac/build.sh first)
set -euo pipefail
repo=$(cd "$(dirname "$0")/../.." && pwd)
app=${1:-$repo/build/mac/G80 Apps.app}
out=$repo/docs/screens/mac
tmp=$(mktemp -d /tmp/g80-screens.XXXX)   # short and anonymous: the Sources screen shows this path
trap 'rm -rf "$tmp"' EXIT

cd "$repo"
G80_DEFAULT_PUBKEY_FILE=$repo/tests/fixtures/default_placeholder.pub python3 - "$tmp" <<'PY'
import sys
from pathlib import Path
tmp = Path(sys.argv[1])
sys.path.insert(0, ".")
from g80installer.sources import add_source
from tests.helpers import OTHER_SEED_HEX, build_local_signed_source, make_synthetic_map_card
build_local_signed_source(tmp / "source")
add_source(tmp / "source", config_dir=tmp / "cfg")
build_local_signed_source(tmp / "extra_source", seed=bytes.fromhex(OTHER_SEED_HEX))
make_synthetic_map_card(tmp / "drives" / "GENESIS_SD", sw_version="DH.USA.SOP.10.099")
magic = make_synthetic_map_card(tmp / "drives" / "MAGIC_SD")
(magic / "AppUpgrade.oem").write_bytes(b"oem")
(tmp / "drives" / "USB_STICK").mkdir()

# OLD_SD: a card this installer wrote earlier, since run by the car, now behind: CarPlay 1.1.0 recorded on
# it and the car's report saying launcher 1.4.0 (the reference itself writes it, then it is aged)
import json, shutil
from g80installer.flow import Flow, list_fake_drives, make_fake_eject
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
PY

rm -rf "$out"
mkdir -p "$out"
G80_DEFAULT_PUBKEY_FILE=$repo/tests/fixtures/default_placeholder.pub \
    "$app/Contents/MacOS/G80 Apps" --fake-drives "$tmp/drives" --config-dir "$tmp/cfg" --source "$tmp/source" \
    --tour-extra-source "$tmp/extra_source" --today 2026-12-14 --screenshot-tour "$out"
ls "$out"
