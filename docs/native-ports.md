# Native installer ports — handoff TODO

**Goal (owner):** a clueless elder downloads one installer, runs it, it sets everything up, and they only
have to put the SD card / USB stick in the car. Desktop installers must **rely on native OS capability** —
never assume Python or any runtime is present. These native ports replace the PyInstaller-packaged Python
app as the shipped installer; **each goes into GitHub Releases when it is ready.**

**This doc is the task list for the agents picking up the Windows and Mac ports.** Do **not** expect the two
to be built here together — they are independent handoffs.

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
- **Parity vectors:** generate C4 card-layout vectors from the Python `g80card` (given inputs → exact card
  bytes) and assert the native output matches byte for byte. (TODO: add the vector generator under
  `g80-platform/g80card/tests` / `g80-platform/tests/vectors`.)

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
- Build/test on the IoT-minimal box: `ssh user@DOORWEDGE.local` (see the lab notes; do not disturb its
  DongleSentinel). CI already builds `windows/build.cmd` on `windows-latest`.

## macOS — native Swift / AppKit (`mac/`, to be created)

Target = a normal signed-only-by-us Mac app (no paid cert). **Swift + AppKit, CryptoKit for Ed25519**, a small
BLAKE2b port (CryptoKit has no BLAKE2b), `URLSession` for the source fetch, `ditto`/`DADiskEject` for the
drive work. Reproduce the same `texts.py`/`flow.py` and the `g80card` card logic. Ship an `.app` in a `.dmg`;
wire the macOS half of `docs/cant-open.md` (Gatekeeper → System Settings → Privacy & Security → Open Anyway).

## Release

Each port lands in **GitHub Releases** when ready (tag `v*` → the Release workflow builds and uploads). Until
then, the release workflow's `workflow_dispatch` dry run builds and uploads artifacts without creating a
Release. No release tag has been pushed yet — that is the owner's call.
