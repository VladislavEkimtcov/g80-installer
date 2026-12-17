# Native installer ports — handoff TODO

**Goal (owner):** a clueless elder downloads one installer, runs it, it sets everything up, and they only
have to put the SD card / USB stick in the car. Desktop installers must **rely on native OS capability** —
never assume Python or any runtime is present. These native ports replace the PyInstaller-packaged Python
app as the shipped installer; **each goes into GitHub Releases when it is ready.**

**This doc is the task list for the agents picking up the native ports.** The Python reference is for agents;
the ports are for people. **macOS: done** (`mac/`, 2026-12-17, see below). **Windows: steps 2+ open.**

## Lockstep: PARITY.md and spec/ (read this first)

The ports are kept at parity the way [broadsheet](https://github.com/VladislavEkimtcov/broadsheet) keeps its TV,
phone and Windows apps: [`../PARITY.md`](../PARITY.md) has one row per user-visible feature with a status per
implementation, the code carries `feature: <id>` tags, and `tools/parity.py` checks both in CI. Your list of
work is `python3 tools/parity.py`'s `owed` lines for your port.

Behaviour is not described in prose for you to re-derive: it is **exported from the reference into
[`../spec/`](../spec/)** and your tests must read it:

| File | Your tests must |
|---|---|
| `spec/texts.json` | have every string, verbatim (best: load the file itself, as the Mac app does) |
| `spec/cases/*.json` | give the same answers (`format_bytes`, semver rules, the updater's `update.json`, the card screen's update offer and done-text rule in `update_offer.json`) |
| `spec/vectors/source/` | verify it (TEST key) and accept its packages |
| `spec/vectors/card/` | for each case in `cases.json`: copy `before/` (missing = empty stick), run your card writer with the listed core, arm and apps (STATE time = `stamp`), and match `after.txt` exactly: every folder, every file's SHA-256 and executable bit (`d <path>` / `f <path> <sha256> <x|->`), or the refusal text with the card unchanged (`<card>` stands for the card's path) |

`mac/Tests/TestCore.swift` (`cardVectorTests`) is a working example of the card-vector runner.

## The reference is the Python app — match it

`g80installer/` is the oracle. Each native port must reproduce its behaviour, screen for screen and byte for
byte on the card. Read these modules and keep parity:

| Python module | What the native port must reproduce |
|---|---|
| `texts.py` | every user-facing string, verbatim (incl. the done-screen: popup + menu path) |
| `flow.py` | the state machine: welcome → pick apps → recognize card → plan → confirm → apply → verify → eject → done |
| `recognize.py` | SD vs USB vs blank/other; the USB-stick rule (no update popup → Settings menu path; CarPlay greyed on a USB stick) |
| `sources.py` | the built-in default source + TOFU for added sources ("Apps from this source can change anything in your car. Only add sources you trust."), key-fingerprint confirm on first use |
| `download.py` | fetch `.g80pkg` by URL, verify SHA-256 against the signed index before use |
| `plan.py` | version gate vs what the card already carries; already-installed / newer-unit cases |
| `apply.py` | write apps + core onto the card, arm the cartridge, stash the OEM root files, write `STATE`/manifest |
| `drives.py` | enumerate removable drives; **native eject** (see the AGENTS eject order) |
| the card half of `g80card` (`g80-platform/g80card`) | package check, index parse/validate, install, arm, stash, STATE, manifest |
| `docs/cant-open.md` | the SmartScreen / Gatekeeper "Can't open it?" guide; keep screenshots current for each native build |

Crypto is already specified and tested: minisign (`Ed`/`ED`), Ed25519 verify, BLAKE2b-512 prehash, key id =
first 8 bytes of SHA-512(pub). See `windows/src/Crypto/` for the C# reference.

## Hard rules for both ports

- **No OEM bytes, no car/personal identifiers** in this repo (CI rejects the known ones).
- **Keep card file line endings exactly as the OEM file has them.** The card's root `.ver` (the file the car's
  update manager reads) is LF. A naive text-mode rewrite turns the whole file CRLF and the car rejects the
  update. This was a real bug in the Python path on Windows — fixed in `g80card` by keeping line endings; the
  native ports must do the same for `.ver`, `.lge.upgrade.xml`, manifests, and the signature/index files.
- **Writes only under the user profile**; run as the invoking user (no elevation prompt).
- **Assume no internet at install time** beyond the one source fetch; degrade gracefully offline.
- Test card payloads in the emulator (`g80-platform/tests/emulator_e2e.sh --card-dir <card> E3 E4`) before any
  physical media, same as the Python path.
- **Parity vectors:** done: `spec/vectors/card` (14 cases from `g80card.install_card`, generator
  `tools/parity.py --export`). The Mac port matches all of them byte for byte.

## Windows — native C# / WPF (`windows/`)

Target = IoT-minimal baseline (Windows 10/11 IoT Enterprise LTSC): **.NET Framework 4.8, in-box `csc`
(C# 5) and MSBuild 4 with the WPF targets, PowerShell 5.1**. No `dotnet`, no NuGet, no VC++ redist, no Store,
no Python. Ship **one self-contained `.exe`**, `asInvoker`, tens of MB. C# 5 means: no string interpolation,
no `?.`, no `nameof`, no expression-bodied members.

- **Done (step 1):** `windows/src/Crypto/` — Ed25519 verify, BLAKE2b-512, minisign parse/verify. 15 tests pass
  with the in-box compiler (`windows/build.cmd`); CI runs them on `windows-latest`.
- **TODO (steps 2+):**
  1. Index parser/validator (JSON via the in-box `System.Web.Extensions` `JavaScriptSerializer` or
     `DataContractJsonSerializer`); honour the spec-91 refusals (unknown required field, newer format →
     "this source needs a newer installer").
  2. Package check + card install / arm / stash / STATE / manifest in C# (mirror `g80card`), using
     `System.IO.Compression(.FileSystem)` for `.g80pkg` (zip).
  3. Drive detection + native eject (WMI / `DeviceIoControl`), the SD-vs-USB recognition, the version gate.
  4. Source handling + TOFU + download with SHA-256.
  5. WPF screens via the in-box MSBuild (legacy ToolsVersion 4.0 `.csproj`, `Microsoft.WinFx.targets`,
     `PresentationBuildTasks`); reproduce `texts.py`/`flow.py`.
  6. Report `.zip`; wire `docs/cant-open.md` (Windows SmartScreen "More info → Run anyway").
  7. After the card is written, record each app at `g80apps/<id>/.package.json` (the package's own
     `package.json` bytes), verify it with the rest, and read it back for the update offer
     (`card.update_offer`); Remove Apps keeps the recorded version when it repacks an app.
  8. The self-updater (`update.self`): SleepPicker's `AutoUpdater.cs` is the model (same owner, same in-box
     toolchain): `HEAD /releases/latest`, stage `<exe>.new`, swap on exit; cases in `spec/cases/update.json`.
  9. Tests read `spec/` (table above); tag each feature `// feature: <id>` and turn its `⏳` into `✅` in
     `PARITY.md` in the same commit. The Mac port (`mac/Sources/Core/`) is a second, complete reading of the
     reference when a Python detail is unclear.
- Build/test on the IoT-minimal box: `ssh user@DOORWEDGE.local` (see the lab notes; do not disturb its
  DongleSentinel). CI already builds `windows/build.cmd` on `windows-latest`.

## macOS — native Swift / AppKit (`mac/`) — DONE 2026-12-17

Swift + AppKit, macOS 11+, universal, ~1.5 MB, built by `mac/build.sh` with Apple's tools only. Every
reference feature in `PARITY.md` is ✅, plus the self-updater (`update.self`, in the style of SleepPicker:
`HEAD /releases/latest`, fixed asset `G80-Apps-macOS.zip`, staged beside the app, swapped on quit). Card bytes
match `spec/vectors/card`; a real FAT32 volume and the native eject are tested (`--disk-image`); a card it
wrote ran through the platform emulator's E3/E4 (`tools/emulator_dryrun.sh --native`). Details and the
updater's rules: [`../mac/README.md`](../mac/README.md). The release workflow now ships this app as the macOS
`.dmg`; the PyInstaller Mac build is no longer released.

Gatekeeper's first-open steps were checked on macOS 15 with a quarantined copy of the release `.dmg`
(2026-12-17); the screenshots are in `cant-open.md`. A locally built `.dmg` never shows that dialog: only
downloaded (quarantined) files are checked.

## Release

Each port lands in **GitHub Releases** when ready (tag `v*` → the Release workflow builds and uploads). Until
then, the release workflow's `workflow_dispatch` dry run builds and uploads artifacts without creating a
Release. No release tag has been pushed yet — that is the owner's call.

One version for every port (`g80installer/__init__.py`); the release refuses a tag that differs from it.
**Updater contract (Windows too):** each release must carry the port's updater asset under a fixed name
(`G80-Apps-macOS.zip`; pick one for Windows, e.g. `G80-Apps-Windows.exe`, and never rename it), and the
port reads the newest version from `HEAD /releases/latest`'s `Location` as `spec/cases/update.json` says.
