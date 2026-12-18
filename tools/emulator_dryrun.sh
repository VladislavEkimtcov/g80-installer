#!/bin/bash
# Installer dry run (split plan T3.4): the desktop installer prepares a copy of the real OEM map card, then
# the emulator runs it the owner's way.
#
#   tools/emulator_dryrun.sh [--keep] [--native | --native-windows] [--packages <dir>]
#
# --packages <dir>: skip step 1 and use the .g80pkg files in <dir> (for example the GitHub Release assets),
#   so what is about to be listed in a source is what the emulator runs. The apps checked are the ones there.
# --native: step 3 runs the native macOS port's Flow (mac/, built by mac/build.sh) instead of the Python
# reference's, so the card the car sees was written by the Mac app's own code.
# --native-windows: the same with the Windows port's Flow (windows/src, the C# 5 code the in-box compiler builds),
# run here on .NET 8 through windows/dev/tests (needs the dotnet SDK on this Mac).
#
# 1. Packages built only from the new repos: the platform (./build.sh, g80card pack-core) and the four app
#    repos beside it (package.sh), put in a local source signed with the platform's TEST key.
# 2. A card folder holding the OEM card's real root package files (checked against the backup's SHA-256
#    list) and a stand-in map file.
# 3. The installer's Flow, the state machine the window runs, from the welcome screen to "done":
#    the card is found and recognised as a map card, CarPlay is ticked by default, the other three apps are
#    ticked, Install, then the eject. Nothing here imports Tk: the window's buttons call these same methods.
# 4. g80-platform tests/emulator_e2e.sh --card-dir <that card> E3 E4: factory unit, insert, OK on UISM's
#    update popup, tap "Install Apps launcher", INSTALLED and the restart, card disarmed, the grid lists
#    CarPlay, 20 Questions and Durak, and they open from their tiles.
#
# Needs the developer's own OEM backups and emulator images (as the platform E2E). Instance 1 by default;
# never instance 3. Evidence: build/dryrun/<stamp>/ and the platform's build/e2e/<stamp>/.
set -u
here=$(cd "$(dirname "$0")/.." && pwd)
PLAT=${G80_PLATFORM:-$(cd "$here/../g80-platform" && pwd)}
APPS_DIR=${G80_APPS_DIR:-$(cd "$here/.." && pwd)}
export G80_INSTANCE=${G80_INSTANCE:-1}
[ "$G80_INSTANCE" = 3 ] && { echo "instance 3 belongs to another agent" >&2; exit 2; }
KEEP=""; NATIVE=""; PKGS=""
while [ $# -gt 0 ]; do
    case "$1" in --keep) KEEP=--keep ;; --native) NATIVE=mac ;; --native-windows) NATIVE=windows ;;
                 --packages) PKGS=$(cd "$2" && pwd); shift ;; esac
    shift
done
OEM=${G80_OEM_STOCK:-$HOME/Downloads/NaU/magic_sd/g80mod/oem_stock}
LIST=${G80_OEM_LIST:-$HOME/Downloads/NaU/oem_sd_card_backup_20261120/files_sha256.txt}
VER=2017_G80_9_2_in_touch_USA.ver
EV=$here/build/dryrun/$(date +%Y%m%d_%H%M%S)
src=$EV/source; drives=$EV/drives; card=$drives/GENESIS_SD; cfg=$EV/config
mkdir -p "$src" "$card/Data" "$cfg"
G80CARD() { PYTHONPATH="$PLAT/g80card" python3 -m g80card "$@"; }

if [ -n "$PKGS" ]; then
    echo "== packages (given: $PKGS)"
    cp "$PKGS"/*.g80pkg "$src/" && ls "$src"
    ( cd "$PLAT" && [ -f build/launcher/VERSION ] || ./build.sh ) > "$EV/build_platform.txt" 2>&1
else
echo "== packages (from the new repos)"
    ( cd "$PLAT" && ./build.sh ) > "$EV/build_platform.txt" 2>&1 || { echo "platform build failed"; tail -20 "$EV/build_platform.txt"; exit 1; }
    G80CARD pack-core "$PLAT" "$src/core.g80pkg" > "$EV/pack_core.txt" 2>&1 || { echo "pack-core failed"; tail -20 "$EV/pack_core.txt"; exit 1; }
    for a in carplay durak q20 broadsheet; do
        d=$APPS_DIR/g80-app-$a
        G80_PLATFORM=$PLAT "$d/package.sh" > "$EV/package_$a.txt" 2>&1 || { echo "package $a failed"; tail -20 "$EV/package_$a.txt"; exit 1; }
        f=$(sed -n 's/^path: *//p' "$EV/package_$a.txt" | tail -1)
        cp "$f" "$src/" && echo "  $(basename "$f")  ($(git -C "$d" log -1 --format=%h))"
    done
    c=$(PYTHONPATH="$PLAT/g80card" python3 -c 'import g80card, sys; m = g80card.check_package(sys.argv[1]); print("%s-%s.g80pkg" % (m["id"], m["version"]))' "$src/core.g80pkg") \
        && mv "$src/core.g80pkg" "$src/$c" && echo "  $c  (platform $(git -C "$PLAT" log -1 --format=%h))"
fi
APPS=$(PYTHONPATH="$PLAT/g80card" python3 -c 'import g80card, glob, sys
print(" ".join(sorted(m["id"] for m in (g80card.check_package(f) for f in glob.glob(sys.argv[1] + "/*.g80pkg")) if m["type"] == "app")))' "$src")
export G80_E2E_APPS="$APPS"
echo "  apps: $APPS"

echo "== the card (OEM root files + stand-in map)"
for f in AppUpgrade .lge.upgrade.xml .lge.upgrade_enc.xml $VER; do
    [ "$(shasum -a 256 "$OEM/$f" | cut -c1-64)" = "$(grep " \./$f\$" "$LIST" | cut -c1-64)" ] || { echo "$OEM/$f is not the OEM card's file"; exit 1; }
    cp "$OEM/$f" "$card/$f"
done
echo "stand-in map data" > "$card/Data/map_standin.bin"

echo "== the installer, welcome to done"
( cd "$here" && NATIVE=$NATIVE G80_PLATFORM=$PLAT python3 - "$src" "$drives" "$cfg" "$PLAT" <<'PY'
import json, os, sys
from pathlib import Path
src, drives, cfg, plat = (Path(a) for a in sys.argv[1:5])
from g80installer._platform import g80card
from g80installer.flow import Flow, list_fake_drives, make_fake_eject
from g80installer.sources import add_source
from g80installer.texts import TEXTS

# the local source: an index of the real packages, signed with the platform's TEST key
seed = next(bytes.fromhex(l.strip()) for l in (plat / "tests/vectors/index/test.seed.hex").read_text().splitlines()
            if l.strip() and not l.startswith("#"))
pk = []
for f in sorted(src.glob("*.g80pkg")):
    m = g80card.check_package(f)
    e = {"id": m["id"], "name": m["name"], "version": m["version"], "type": m["type"],
         "url": "https://example.invalid/pkgs/" + f.name, "sha256": g80card.sha256_file(f),
         "size": f.stat().st_size, "cars": m.get("cars", []), "media": m.get("media", ["sd", "usb"]),
         "description": m.get("description", "")}
    if "requires" in m:
        e["requires"] = m["requires"]
    pk.append(e)
index = (json.dumps({"format": 1, "name": "Dry run (TEST key)", "maintainer": "dry run",
                     "updated": "2026-12-17T00:00:00Z", "packages": pk}, indent=2) + "\n").encode()
(src / "index.json").write_bytes(index)
pub = g80card.pubkey_text(seed, untrusted_comment="TEST KEY - never sign a real index")
(src / "key.pub").write_text(pub)
(src / "index.json.minisig").write_text(
    g80card.sign_minisig(seed, index, trusted_comment="timestamp:1765929600 file:index.json"))
add_source(str(src), pubkey_text=pub, config_dir=cfg)
if os.environ.get("NATIVE"):
    sys.exit(0)   # the native port walks the screens (below)

ejected = []
flow = Flow(config_dir=cfg, list_drives_fn=lambda: list_fake_drives(drives),
            eject_fn=make_fake_eject(config_dir=cfg, log_sink=ejected), override_source=str(src))
fails = 0
def check(ok, what, detail=""):
    global fails
    print("  %s %s%s" % ("PASS" if ok else "FAIL", what, "" if ok else ": %s" % detail))
    fails += 0 if ok else 1
flow.next_from_welcome(background=False)
s = flow.card_summary()
check(flow.state == "card" and s["title"] == TEXTS["card_title_map"], "the card is found and called a map card",
      "%s %s" % (flow.state, s.get("title")))
opts = {o.id: o for o in flow.app_options}
want = os.environ.get("G80_E2E_APPS", "carplay durak q20 broadsheet").split()
check(set(opts) >= set(want), "the apps are offered (%s)" % ", ".join(want), sorted(opts))
check(opts.get("carplay") is not None and opts["carplay"].allowed and opts["carplay"].selected_by_default,
      "CarPlay allowed and ticked by default")
flow.set_selected_apps(want)
check(flow.start_install(background=True), "Install starts")
flow.wait_idle(timeout=300)
check(flow.state == "done", "done screen", "%s %s %s" % (flow.state, flow.error_title, flow.error_message))
check(flow.done_message == TEXTS["done_update_needed"], "done: the car needs the update (%r)" % flow.done_message)
check(len(ejected) == 1, "the card was ejected once", ejected)
st = g80card.card_state(drives / "GENESIS_SD")
check(sorted(st["apps"]) == sorted(want), "the card holds the apps", st)
print("  card: %s" % json.dumps(st, sort_keys=True))
sys.exit(1 if fails else 0)
PY
) 2>&1 | tee "$EV/installer.txt"
[ "${PIPESTATUS[0]}" = 0 ] || { echo "installer part FAILED"; exit 1; }
if [ "$NATIVE" = mac ]; then
    echo "== the native macOS port, welcome to done"
    t=$here/build/mac/g80mac-tests
    [ -x "$t" ] || { echo "no $t: run mac/build.sh first"; exit 1; }
    "$t" flow-dryrun "$src" "$drives" "$cfg" --repo "$here" --apps "$APPS" 2>&1 | tee "$EV/installer_native.txt"
    [ "${PIPESTATUS[0]}" = 0 ] || { echo "native installer part FAILED"; exit 1; }
elif [ "$NATIVE" = windows ]; then
    echo "== the native Windows port (its C# code on .NET 8), welcome to done"
    dotnet build "$here/windows/dev/tests" -nologo -v q > "$EV/build_windows_tests.txt" 2>&1 || { echo "windows/dev/tests build failed"; tail -20 "$EV/build_windows_tests.txt"; exit 1; }
    dotnet "$here/windows/dev/tests/bin/Debug/net8.0/g80tests.dll" flow-dryrun "$src" "$drives" "$cfg" --repo "$here" --apps "$APPS" 2>&1 | tee "$EV/installer_native.txt"
    [ "${PIPESTATUS[0]}" = 0 ] || { echo "native installer part FAILED"; exit 1; }
fi

echo "== the emulator, the owner's way (platform E2E E3 E4 with this card)"
"$PLAT/tests/emulator_e2e.sh" --card-dir "$card" $KEEP E3 E4 2>&1 | tee "$EV/emulator.txt"
rc=${PIPESTATUS[0]}
echo "dry run $([ "$rc" = 0 ] && echo PASS || echo FAIL); evidence $EV"
exit "$rc"
