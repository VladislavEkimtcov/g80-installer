#!/usr/bin/env python3
"""Keeps the Python reference and the native ports (Mac, Windows) in lockstep. Standard library only.

    python3 tools/parity.py                    # PARITY.md vs. the `feature: <id>` tags in each port's code
    python3 tools/parity.py --diff origin/main # also: one port changed without PARITY.md
    python3 tools/parity.py --export           # rewrite spec/ from the reference (texts, cases, vectors)
    python3 tools/parity.py --export --fresh-source   # also rebuild the signed TEST source's packages
    python3 tools/parity.py --check-export     # fail when spec/ is not what the reference makes now

The reference (g80installer/ + g80-platform's g80card) is for agents: it is the oracle and the test bed.
The ports (mac/, windows/) are what people run. spec/ is the contract between them: every port's tests read
spec/texts.json (every user-visible string), spec/cases/*.json (behaviour with a right answer) and
spec/vectors/ (a signed TEST source and byte-exact card layouts that g80card itself produced). Change the
reference, re-export, and each port's tests say what it now owes.

Fails (exit 1) when:
  - a ✅ cell has no tag for its ID in that port's code
  - a tag names an ID that isn't in PARITY.md, or sits in a port's code where the row says — (n/a)
  - a ⚠️ or — row has no note, or an ID is listed twice
  - (--diff) some ports' code changed since BASE, others' didn't, PARITY.md didn't, and no commit in the
    range has a `Parity: none` trailer
  - (--check-export) spec/ differs from a fresh export
Lists the ⏳ rows (owed ports) as warnings.
"""
import datetime
import filecmp
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LEDGER = "PARITY.md"
PLATFORMS = {
    # name: (column, source trees, file extensions, tag comment, paths that count as "this port changed")
    "Reference": (2, ("g80installer", "tools/screenshots.py"), (".py",), "#", ("g80installer/",)),
    "Mac": (3, ("mac/Sources",), (".swift",), "//", ("mac/Sources/",)),
    "Windows": (4, ("windows/src",), (".cs", ".xaml"), "//", ("windows/src/",)),
}
COLUMNS = 3 + len(PLATFORMS)
TAG = re.compile(r"(?://|#)\s*feature:\s*([a-z0-9_.,\s-]+)")
ROW = re.compile(r"^\|\s*`([a-z0-9_.-]+)`\s*\|")
STAMP = "2026-12-17T12:00:00"  # the fixed STATE time in the card vectors


def status(cell):
    cell = cell.strip()
    for mark, name in (("✅", "done"), ("⏳", "owed"), ("⚠️", "divergent"), ("—", "n/a")):
        if cell.startswith(mark):
            return name
    return None


def read_ledger(errors):
    rows = {}
    with open(os.path.join(ROOT, LEDGER), encoding="utf-8") as f:
        for n, line in enumerate(f, 1):
            m = ROW.match(line)
            if not m:
                continue
            cells = [c.strip() for c in line.strip().strip("|").split("|")]
            fid = m.group(1)
            if len(cells) != COLUMNS:
                errors.append("%s:%d: %s: expected %d columns (ID, Feature, %s, Notes)"
                              % (LEDGER, n, fid, COLUMNS, ", ".join(PLATFORMS)))
                continue
            if fid in rows:
                errors.append("%s:%d: %s is listed twice" % (LEDGER, n, fid))
            notes = cells[COLUMNS - 1]
            row = {"line": n, "notes": notes}
            for plat, (col, _, _, _, _) in PLATFORMS.items():
                s = status(cells[col])
                if s is None:
                    errors.append("%s:%d: %s: %s cell %r is not ✅, ⏳, ⚠️ or —" % (LEDGER, n, fid, plat, cells[col]))
                row[plat] = s
                row[plat + " cell"] = cells[col]
                if s in ("divergent", "n/a") and not notes:
                    errors.append("%s:%d: %s is %s on %s but has no note saying why" % (LEDGER, n, fid, s, plat))
            rows[fid] = row
    return rows


def read_tags(trees, exts):
    tags = {}
    for tree in trees:
        base = os.path.join(ROOT, tree)
        walker = [(os.path.dirname(base), [], [os.path.basename(base)])] if os.path.isfile(base) else os.walk(base)
        for dirpath, dirs, files in walker:
            dirs[:] = sorted(d for d in dirs if d != "__pycache__")
            for name in sorted(files):
                if not name.endswith(exts):
                    continue
                path = os.path.join(dirpath, name)
                with open(path, encoding="utf-8") as f:
                    for n, line in enumerate(f, 1):
                        for m in TAG.finditer(line):
                            for fid in m.group(1).split(","):
                                fid = fid.strip()
                                if fid:
                                    tags.setdefault(fid, []).append("%s:%d" % (os.path.relpath(path, ROOT), n))
    return tags


def check_diff(base, errors):
    def git(*args):
        return subprocess.run(("git",) + args, cwd=ROOT, capture_output=True, text=True, check=True).stdout

    if not base or set(base) == {"0"}:
        print("parity: no base to diff against, skipping the diff check")
        return
    try:
        changed = git("diff", "--name-only", base, "HEAD").split()
        messages = git("log", "--format=%B", base + "..HEAD")
    except subprocess.CalledProcessError as e:
        errors.append("git diff against %s failed: %s" % (base, e.stderr.strip()))
        return
    touched = {p: any(c.startswith(pre) for c in changed for pre in prefixes)
               for p, (_, _, _, _, prefixes) in PLATFORMS.items()}
    if LEDGER in changed or all(touched.values()) or not any(touched.values()):
        return
    if re.search(r"^Parity:\s*none\b", messages, re.M | re.I):
        return
    changed_in = [p for p, t in touched.items() if t]
    others = [p for p, t in touched.items() if not t]
    errors.append("only %s changed since %s, and PARITY.md didn't. Port it to %s, or mark it ⏳ there "
                  "in PARITY.md, or add a 'Parity: none' trailer if nothing a user sees changed."
                  % (" and ".join(changed_in), base, " and ".join(others)))


# ------------------------------------------------------------------------------------------- export

def _reference():
    sys.path.insert(0, ROOT)
    os.environ.setdefault("G80_DEFAULT_PUBKEY_FILE", os.path.join(ROOT, "tests", "fixtures", "default_placeholder.pub"))
    from g80installer._platform import g80card  # noqa: E402
    from g80installer import flow as flow_mod  # noqa: E402
    from g80installer.texts import TEXTS  # noqa: E402
    from tests import helpers  # noqa: E402
    return g80card, flow_mod, TEXTS, helpers


def _manifest(root):
    """Every dir and file under root: 'd <path>' and 'f <path> <sha256> <x|->', sorted."""
    lines = []
    for dirpath, dirs, files in os.walk(root):
        dirs.sort()
        rel_dir = os.path.relpath(dirpath, root)
        if rel_dir != ".":
            lines.append("d " + rel_dir.replace(os.sep, "/"))
        for name in sorted(files):
            p = os.path.join(dirpath, name)
            with open(p, "rb") as f:
                digest = hashlib.sha256(f.read()).hexdigest()
            rel = os.path.relpath(p, root).replace(os.sep, "/")
            lines.append("f %s %s %s" % (rel, digest, "x" if os.stat(p).st_mode & 0o111 else "-"))
    return "\n".join(sorted(lines)) + "\n"


def _fixed_stamp(g80card):
    class _DT(datetime.datetime):
        @classmethod
        def now(cls, tz=None):
            return datetime.datetime(2026, 12, 17, 12, 0, 0)

    import g80card.card as card_mod
    card_mod.datetime = type("dtmod", (), {"datetime": _DT})


def export(out, reuse_source=None):
    g80card, flow_mod, TEXTS, helpers = _reference()
    from pathlib import Path

    out = Path(out)
    # hand-written files (spec/README.md, cases without a "generated" key) are read before anything is removed
    hand_files = {}
    spec_dir = Path(ROOT) / "spec"
    if (spec_dir / "README.md").is_file():
        hand_files["README.md"] = (spec_dir / "README.md").read_bytes()
    for f in sorted((spec_dir / "cases").glob("*.json")) if (spec_dir / "cases").is_dir() else []:
        if not json.loads(f.read_text(encoding="utf-8")).get("generated"):
            hand_files["cases/" + f.name] = f.read_bytes()
    if out.exists():
        shutil.rmtree(out)
    (out / "cases").mkdir(parents=True)
    for rel, data in hand_files.items():
        (out / rel).write_bytes(data)

    # texts: every user-visible string, verbatim
    (out / "texts.json").write_text(json.dumps(TEXTS, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    sizes = [0, 1, 1023, 1024, 1536, 5427, 1048575, 1048576, 9_800_000_000, 1073741824, 47_700_000_000]
    (out / "cases" / "format_bytes.json").write_text(json.dumps({
        "generated": "tools/parity.py --export from g80installer.flow.format_bytes",
        "cases": [{"in": n, "expect": flow_mod.format_bytes(n)} for n in sizes]}, indent=2) + "\n", encoding="utf-8")

    vers = ["0.0.0", "1.2.3", "10.0.1", "01.2.3", "1.2", "1.2.3.4", "1.2.3-rc1", " 1.2.3", "v1.2.3", "1.10.0", "1.9.9"]
    sem = []
    for v in vers:
        sem.append({"in": v, "valid": g80card.is_valid_semver(v)})
    order = [["1.9.9", "1.10.0", -1], ["1.5.0", "1.5.0", 0], ["2.0.0", "1.99.99", 1], ["0.0.1", "0.1.0", -1]]
    for o in order:
        a, b = g80card.parse_semver(o[0]), g80card.parse_semver(o[1])
        o[2] = (a > b) - (a < b)
    (out / "cases" / "semver.json").write_text(json.dumps({
        "generated": "tools/parity.py --export from g80card.is_valid_semver / parse_semver",
        "valid": sem, "compare": [{"a": a, "b": b, "expect": c} for a, b, c in order]}, indent=2) + "\n", encoding="utf-8")

    # the update offer (card.update_offer) and the done text (flow.done), from the reference's functions
    from g80installer.recognize import CardInfo, CarReport
    from g80installer.flow import AppOption, update_lines

    def info(state="none", action="none", armed=None, car=None, versions=None):
        rep = None
        if car is not None:
            rep = CarReport(folder="g80probe/x", result_code="installed" if car else "unknown", result_text=None,
                            shell_version=None, launcher_version=car or None, status="installed" if car else "unknown")
        return CardInfo(mount="/card", kind="map_card", medium="sd", card_sw_version=None, card_state=state,
                        action=action, apps=sorted((versions or {}).keys()), g80cp_off=False,
                        armed_shell_version=None, armed_launcher_version=armed, car_report=rep, free_bytes=0,
                        total_bytes=0, problems=[], app_versions=dict(versions or {}))

    def opt(app_id, name, version, installed, allowed=True):
        return AppOption(id=app_id, name=name, version=version, size_bytes=0, description="", entry={},
                         allowed=allowed, reason=None, selected_by_default=False, installed_version=installed)

    scenarios = [
        ("fresh card, car never set up", info(), "1.5.0", [opt("carplay", "CarPlay", "1.2.0", None)]),
        ("car reports an older system", info(state="disarmed", car="1.4.0"), "1.5.0", []),
        ("car up to date", info(state="disarmed", car="1.5.0"), "1.5.0", []),
        ("car newer than the source", info(state="disarmed", car="1.6.0"), "1.5.0", []),
        ("no report, card armed with an older system", info(state="armed", action="install", armed="1.4.0"), "1.5.0", []),
        ("card already carries the newest system", info(state="armed", action="install", armed="1.5.0", car="1.4.0"), "1.5.0", []),
        ("card armed for restore", info(state="armed", action="restore", armed="1.4.0"), "1.5.0", []),
        ("no core in the sources", info(state="disarmed", car="1.4.0"), None, []),
        ("apps: older, same, newer, unknown, not allowed", info(state="disarmed", car="1.5.0"), "1.5.0", [
            opt("carplay", "CarPlay", "1.2.0", "1.1.0"), opt("q20", "Twenty Questions", "1.1.0", "1.1.0"),
            opt("durak", "Durak", "1.0.0", "1.0.1"), opt("broadsheet", "Broadsheet", "1.0.0", None),
            opt("old", "Old", "2.0.0", "1.0.0", allowed=False)]),
        ("patch numbers compare as numbers", info(state="disarmed", car="1.9.0"), "1.10.0",
         [opt("carplay", "CarPlay", "1.10.0", "1.9.9")]),
    ]
    out_cases = []
    for name, ci, core_v, opts in scenarios:
        core = {"id": "g80.core", "version": core_v} if core_v else None
        out_cases.append({
            "name": name, "card_state": ci.card_state, "action": ci.action, "armed_launcher": ci.armed_launcher_version,
            "car_launcher": ci.car_report.launcher_version if ci.car_report else None,
            "car_status": ci.car_report.status if ci.car_report else None, "core": core_v,
            "apps": [{"id": o.id, "name": o.name, "offered": o.version, "installed": o.installed_version,
                      "allowed": o.allowed} for o in opts],
            "expect": update_lines(ci, core, opts)})
    (out / "cases" / "update_offer.json").write_text(json.dumps({
        "generated": "tools/parity.py --export from g80installer.flow.update_lines",
        "done_text": {"armed": "done_update_needed", "other": "done_no_update",
                      "rule": "after a run: the card's STATE says armed -> done_update_needed, else done_no_update"},
        "cases": out_cases}, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    # source addresses: what counts as the same source (sources.default, sources.tofu)
    from g80installer.sources import DEFAULT_SOURCE_URL, is_default_source, source_key
    # the owner's name is spelled one way only (VladislavEkimtcov): case-insensitivity is shown on example hosts
    addrs = [DEFAULT_SOURCE_URL, "https://VladislavEkimtcov.github.io/g80-source",
             "https://VladislavEkimtcov.github.io/g80-source/index.json", "https://VladislavEkimtcov.github.io/G80-Source/",
             "https://example.github.io/my-source", "https://Example.GitHub.io/my-source/",
             "https://EXAMPLE.GITHUB.IO/my-source/index.json", "https://example.github.io/My-Source/"]
    keys = [source_key(a) for a in addrs]
    (out / "cases" / "source_key.json").write_text(json.dumps({
        "generated": "tools/parity.py --export from g80installer.sources.source_key / is_default_source",
        "about": "same_as: the first case that is the same source (host names ignore case, paths do not)",
        "default": DEFAULT_SOURCE_URL,
        "cases": [{"in": a, "same_as": keys.index(k), "is_default": is_default_source(a)} for a, k in zip(addrs, keys)]},
        indent=2) + "\n", encoding="utf-8")

    # which source a package comes from when several list it (sources.first_wins)
    from g80installer.sources import package_owners

    def ix(*pkgs):
        return {"packages": [dict(zip(("id", "version"), p.split(" "))) for p in pkgs]}

    merges = [
        ("one source", [ix("g80.core 1.5.0", "carplay 1.2.0", "carplay 1.3.0")]),
        ("an added source cannot replace the system or an app, whatever the version",
         [ix("g80.core 1.5.0", "carplay 1.2.0"), ix("g80.core 99.0.0", "carplay 99.0.0", "weather 1.0.0")]),
        ("two added sources with the same app: the one added first", [ix("g80.core 1.5.0"), ix("weather 1.0.0"), ix("weather 2.0.0", "notes 1.0.0")]),
        ("nothing", []),
    ]
    (out / "cases" / "package_owners.json").write_text(json.dumps({
        "generated": "tools/parity.py --export from g80installer.sources.package_owners",
        "about": "indexes in order (default source first); expect: package id -> position of the index it comes from",
        "cases": [{"name": n, "indexes": i, "expect": package_owners(i)} for n, i in merges]},
        indent=2) + "\n", encoding="utf-8")

    # app display order (card.app_order)
    from g80installer.flow import sort_app_order

    order_cases = [
        ("no preference: sorted alphabetically (case-insensitive)",
         [["q20", "20 Questions"], ["durak", "Durak"], ["carplay", "CarPlay"], ["alpha", "alpha"]], []),
        ("full custom order",
         [["aa", "Alpha"], ["bb", "Bravo"], ["cc", "Charlie"]], ["cc", "aa", "bb"]),
        ("partial order: listed first, rest alphabetically after",
         [["aa", "Alpha"], ["bb", "Bravo"], ["cc", "Charlie"], ["dd", "delta"]], ["cc", "aa"]),
        ("stale and duplicate ids ignored",
         [["aa", "Alpha"], ["bb", "Bravo"], ["cc", "Charlie"]], ["ghost", "bb", "bb", "aa"]),
        ("case-insensitive tie-break by name then id",
         [["b", "alpha"], ["a", "alpha"], ["c", "Alpha"]], []),
    ]
    (out / "cases" / "app_order.json").write_text(json.dumps({
        "generated": "tools/parity.py --export from g80installer.flow.sort_app_order",
        "cases": [{"name": n, "items": items, "order": order,
                   "expect": sort_app_order([tuple(x) for x in items], order)}
                  for n, items, order in order_cases]}, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    # what a card is, from the files on it (card.recognize)
    from g80installer.recognize import inspect as inspect_card

    xml, stashed, navi = ".lge.upgrade.xml", "g80apps/.installer/stash/.lge.upgrade.xml", "Bin/AppNavi"
    layouts = [
        ("factory map card", [xml, "AppUpgrade", navi, "Data/map.bin", "HU/rootfs.img", "IBOX.tar"]),
        ("map data and an update manifest, no map program", [xml, "Data/map.bin"]),
        ("the manifest is in our stash", [stashed, "Data/map.bin"]),
        ("trimmed by G80 Map Trimmer: no update files", [navi, "Data/map.bin", "G80MapTrimmer.json"]),
        ("trimmed, with apps", [navi, "Data/map.bin", "G80MapTrimmer.json", "g80apps/q20/app.ini"]),
        ("map data alone", ["Data/map.bin"]),
        ("apps stick", ["g80apps/q20/app.ini"]),
        ("apps stick with a manifest", [xml, "g80apps/q20/app.ini"]),
        ("other files", ["photo.jpg"]),
        ("magic card", ["AppUpgrade.oem", xml, navi, "Data/map.bin"]),
    ]
    kind_cases = []
    for name, files in layouts:
        with tempfile.TemporaryDirectory() as d:
            for rel in files:
                f = Path(d) / rel
                f.parent.mkdir(parents=True, exist_ok=True)
                f.write_bytes(b"x")
            info = inspect_card(d)
            kind_cases.append({"name": name, "files": files, "expect": {"kind": info.kind, "medium": info.medium}})
    (out / "cases" / "card_kind.json").write_text(json.dumps({
        "generated": "tools/parity.py --export from g80installer.recognize.inspect",
        "cases": kind_cases}, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    # the factory update block (card.factory_block): the manifest before and after
    from g80installer.factory import blocked_manifest, is_blocked_manifest

    def manifest(ver, date, eol="\r\n", country=True):
        return eol.join(['<?xml version="1.0" encoding="utf-8"?>', "<dhavn>", "\t<build-date>%s</build-date>" % date,
                         "\t<version>%s</version>" % ver]
                        + (["\t<versionCountry>%s</versionCountry>" % ver] if country else [])
                        + ['\t<firmware version="1.02" src="/HU/x.bin">hdradio</firmware>', "</dhavn>", ""])

    blocks = []
    for name, text in [("factory, CRLF", manifest("DH.USA.SOP.10.031", "2023-07-12")),
                       ("LF, no versionCountry", manifest("DH.USA.SOP.10.031", "2023-07-12", "\n", False)),
                       ("another car, short number", manifest("DH.KOR.SOP.9.7", "2021-01-02")),
                       ("already blocked", manifest("DH.USA.SOP.10.000", "2000-01-01"))]:
        raw = text.encode("utf-8")
        blocks.append({"name": name, "in": text, "blocked_before": is_blocked_manifest(raw),
                       "expect": blocked_manifest(raw).decode("utf-8")})
    (out / "cases" / "factory_block.json").write_text(json.dumps({
        "generated": "tools/parity.py --export from g80installer.factory.blocked_manifest",
        "cases": blocks}, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    # a signed TEST source (core 1.5.0, carplay sd-only, q20 sd+usb) and its packages
    # Reused when present: the .g80pkg zips' bytes depend on the zlib a Python was built with, and the card
    # vectors depend only on what is inside them. --fresh-source rebuilds them.
    src = out / "vectors" / "source"
    if reuse_source and os.path.isdir(reuse_source):
        shutil.copytree(reuse_source, src)
    else:
        helpers.build_local_signed_source(src)
    helpers.write_listed_sources(src, [helpers.LISTED_EXAMPLE])

    # byte-exact card layouts from g80card.install_card (STATE time fixed)
    _fixed_stamp(g80card)
    core = str(next(src.glob("g80.core-*.g80pkg")))
    carplay = str(src / "carplay-1.2.0.g80pkg")
    q20 = str(src / "q20-1.1.0.g80pkg")
    cards = out / "vectors" / "card"
    work = Path(tempfile.mkdtemp(prefix="g80vec_"))
    cases = []

    def case(name, before_fn, args, note):
        before = work / name / "before"
        before.mkdir(parents=True)
        before_fn(before)
        after = work / name / "after"
        shutil.copytree(before, after)
        result = {"name": name, "note": note, "core": args.get("core"), "arm": args.get("arm"),
                  "apps": args.get("apps", [])}
        pkg_name = {core: "g80.core-1.5.0.g80pkg", carplay: "carplay-1.2.0.g80pkg", q20: "q20-1.1.0.g80pkg"}
        try:
            import io
            import contextlib
            with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
                g80card.install_card(after, core_pkg=args.get("core"), arm=args.get("arm"),
                                     app_pkgs=args.get("apps", []))
            result["error"] = None
        except g80card.CardError as exc:
            result["error"] = str(exc).replace(str(after), "<card>")
        result["core"] = pkg_name.get(result["core"])
        result["apps"] = [pkg_name[a] for a in result["apps"]]
        d = cards / name
        shutil.copytree(before, d / "before")
        (d / "before.txt").write_text(_manifest(before), encoding="utf-8")
        (d / "after.txt").write_text(_manifest(after), encoding="utf-8")
        cases.append(result)
        return after

    def map_card(p, **kw):
        helpers.make_synthetic_map_card(p, **kw)

    def copy_from(src_dir):
        def f(p):
            shutil.rmtree(p)
            shutil.copytree(src_dir, p)
        return f

    armed = case("map_first_arm", map_card, {"core": core, "arm": "install", "apps": [carplay, q20]},
                 "factory map card, first arm: stash the OEM root files, our AppUpgrade, bumped XML, patched .ver")
    case("map_rearm", copy_from(armed), {"core": core, "arm": "install", "apps": [q20]},
         "armed card armed again: stash kept, apps replaced as a whole")
    case("map_apps_only", copy_from(armed), {"apps": [carplay]},
         "no core: only g80apps/ changes; the installer payload is carried over")
    case("map_restore", copy_from(armed), {"core": core, "arm": "restore", "apps": [carplay, q20]},
         "Remove Apps from my car: arm restore, apps kept")
    case("map_stock", copy_from(armed), {"core": core, "arm": "stock", "apps": []},
         "arm stock: writes g80cp_off")

    def disarming(p):
        copy_from(armed)(p)
        st = p / "g80apps" / ".installer" / "STATE"
        st.write_text(st.read_text().replace("state armed", "state disarming"))
        os.replace(p / "g80apps" / ".installer" / "stash" / ".lge.upgrade.xml", p / ".lge.upgrade.xml")
    case("disarming_rearm", disarming, {"core": core, "arm": "install", "apps": [carplay]},
         "power cut during the car's disarm: the factory XML is back at the root; re-arm puts it back in the stash")

    def crlf_ver(p):
        map_card(p)
        v = p / "2017_G80_9_2_in_touch_USA.ver"
        v.write_bytes(v.read_bytes().replace(b"\n", b"\r\n"))
    case("crlf_ver", crlf_ver, {"core": core, "arm": "install", "apps": [carplay]},
         "a .ver with CRLF line ends keeps them (every byte but the two patched fields)")

    def lf_xml(p):
        map_card(p)
        x = p / ".lge.upgrade.xml"
        x.write_bytes(x.read_bytes().replace(b"\r\n", b"\n"))
        (p / "g80cp_off").write_text("off\n")
    case("lf_xml_cp_off", lf_xml, {"core": core, "arm": "install", "apps": [carplay]},
         "an LF .lge.upgrade.xml stays LF; arm install removes g80cp_off")

    case("blank_stick_arm", lambda p: None, {"core": core, "arm": "install", "apps": [q20]},
         "empty USB stick: root files from templates made from the core's SUPPORTED line")
    case("blank_stick_apps", lambda p: None, {"apps": [q20]}, "empty USB stick, apps only")

    def magic(p):
        map_card(p)
        (p / "AppUpgrade.oem").write_bytes(b"oem")
    case("refuse_magic", magic, {"core": core, "arm": "install", "apps": [carplay]}, "magic card: refused, unchanged")

    def ours_unarmed(p):
        map_card(p)
        (p / "AppUpgrade").write_bytes(b"#!/bin/bash\n# G80 Apps: checked installer\n")
    case("refuse_ours_unarmed", ours_unarmed, {"core": core, "arm": "install", "apps": [carplay]},
         "our AppUpgrade at the root without STATE: refused, unchanged")

    def two_vers(p):
        map_card(p)
        (p / "other.ver").write_text("x|AppUpgrade|1|0|0|1\n")
    case("refuse_two_vers", two_vers, {"core": core, "arm": "install", "apps": [carplay]},
         "two .ver files: refused, unchanged")

    def stash_lost(p):
        copy_from(armed)(p)
        (p / "g80apps" / ".installer" / "stash" / "AppUpgrade").write_bytes(b"changed")
    case("refuse_stash_lost", stash_lost, {"core": core, "arm": "install", "apps": [carplay]},
         "a stashed OEM file no longer matches STATE: refused, unchanged")

    (cards / "cases.json").write_text(json.dumps({
        "generated": "tools/parity.py --export: g80card.install_card on each before/ (STATE time %s)" % STAMP,
        "stamp": STAMP, "cases": cases}, indent=2) + "\n", encoding="utf-8")
    shutil.rmtree(work, ignore_errors=True)
    return out


def check_export(errors):
    tmp = tempfile.mkdtemp(prefix="g80spec_")
    try:
        fresh = export(os.path.join(tmp, "spec"), reuse_source=os.path.join(ROOT, "spec", "vectors", "source"))
        cur = os.path.join(ROOT, "spec")
        if os.path.isdir(cur):
            shutil.copytree(cur, os.path.join(tmp, "current"))
            cur = os.path.join(tmp, "current")
        # git keeps no empty folders (a blank stick's before/): an empty folder counts as no folder
        for side in (str(fresh), cur):
            for dirpath, dirs, files in os.walk(side, topdown=False):
                if os.path.isdir(dirpath) and not os.listdir(dirpath):
                    os.rmdir(dirpath)
        diffs = []

        def walk(a, b, rel=""):
            c = filecmp.dircmp(a, b)
            for n in c.left_only:
                diffs.append("only in a fresh export: " + os.path.join(rel, n))
            for n in c.right_only:
                diffs.append("only in spec/: " + os.path.join(rel, n))
            _, mism, errs = filecmp.cmpfiles(a, b, c.common_files, shallow=False)
            for n in mism + errs:
                diffs.append("differs: " + os.path.join(rel, n))
            for d in c.common_dirs:
                walk(os.path.join(a, d), os.path.join(b, d), os.path.join(rel, d))

        if not os.path.isdir(cur):
            errors.append("spec/ is missing: run tools/parity.py --export")
            return
        walk(str(fresh), cur)
        for d in diffs[:20]:
            errors.append("spec/ is stale (%s): run tools/parity.py --export" % d)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def main(argv):
    if "--export" in argv:
        keep = None
        if "--fresh-source" not in argv:
            keep = tempfile.mkdtemp(prefix="g80src_")
            cur = os.path.join(ROOT, "spec", "vectors", "source")
            if os.path.isdir(cur):
                shutil.copytree(cur, os.path.join(keep, "source"))
            keep = os.path.join(keep, "source")
        export(os.path.join(ROOT, "spec"), reuse_source=keep)
        print("spec/ exported from the reference")
        return 0
    errors, warnings = [], []
    rows = read_ledger(errors)
    unknown = set()
    for plat, (_, trees, exts, _, _) in PLATFORMS.items():
        tags = read_tags(trees, exts)
        for fid, where in sorted(tags.items()):
            if fid not in rows:
                if where[0] not in unknown:
                    unknown.add(where[0])
                    errors.append("%s: tag for %s, which isn't in PARITY.md" % (where[0], fid))
            elif rows[fid][plat] == "n/a":
                errors.append("%s: tag for %s, which PARITY.md marks — (n/a) on %s" % (where[0], fid, plat))
        for fid, row in rows.items():
            if row[plat] == "done" and fid not in tags:
                errors.append("%s:%d: %s is ✅ on %s but no `feature: %s` tag is in %s/"
                              % (LEDGER, row["line"], fid, plat, fid, " or ".join(trees)))
            if row[plat] == "owed":
                warnings.append("%s owes %s (%s)" % (plat, fid, row[plat + " cell"]))
    if "--diff" in argv:
        i = argv.index("--diff")
        check_diff(argv[i + 1] if i + 1 < len(argv) else "", errors)
    if "--check-export" in argv:
        check_export(errors)

    for w in warnings:
        print("owed   " + w)
    for e in errors:
        print("ERROR  " + e)
    print("parity: %d features, %d owed, %d errors" % (len(rows), len(warnings), len(errors)))
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
