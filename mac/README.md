# G80 Apps for macOS (native port)

What Mac owners download: one app, Swift + AppKit, nothing else to install (no Python, no frameworks beyond
macOS itself). It prepares the car's map SD card or a USB stick exactly as the Python reference does: the same
screens and words, and the same bytes on the card (checked against `spec/`, see [`../PARITY.md`](../PARITY.md)).

- macOS 11 or later, Apple Silicon and Intel (universal release build), about 1.5 MB.
- Ad-hoc signed, no paid certificate: the first open goes through *Privacy & Security → Open Anyway*
  ([`../docs/cant-open.md`](../docs/cant-open.md)). Updates it installs itself after that need nothing more.
- Writes only to the card, `~/Library/Application Support/G80 Apps` (sources, cache, log: the same files the
  reference uses), `~/Documents` when asked (backup, report), and its own folder when it updates itself.

![card screen](../docs/screens/mac/03_card.png)

## Build and test

```sh
mac/build.sh              # developer build: build/mac/G80 Apps.app (no self-updater), then the tests
mac/build.sh --release    # universal, self-updater on, tests, dist/G80-Apps-Installer-<v>.dmg + dist/G80-Apps-macOS.zip
mac/build.sh --no-test

build/mac/g80mac-tests --repo . --app "build/mac/G80 Apps.app" --disk-image   # + a real FAT32 volume and eject
build/mac/g80mac-tests --repo . --live                                        # + GitHub's real redirect
mac/tools/screenshots.sh                                                      # docs/screens/mac/*.png
mac/tools/make_dmg_layout.sh                                                  # the .dmg window (arrow picture + Finder layout), once per change
tools/emulator_dryrun.sh --native                                             # the car's own installer runs a card this app wrote
```

Only Apple's tools: `swiftc`, `lipo`, `codesign`, `ditto`, `hdiutil`, `plutil` (Xcode or the Command Line
Tools). The tests read `../g80-platform` (or `$G80_PLATFORM`) for the minisign vectors; the screenshot script
and the emulator dry run use the Python reference for their fixtures (developer machines only).

The tests (about 240 checks) cover: every string against `spec/texts.json`; `spec/cases`; BLAKE2b, Ed25519,
CRC-32 and the platform's index vectors; the signed TEST source; the zip reader/writer and package rules;
**all 14 card layouts in `spec/vectors/card`, byte for byte**; the screens headless (map card, re-run,
the update offer, Remove Apps, backup, report, blank stick, refusals, a bad download, adding and removing a
source); the update-offer cases in `spec/cases/update_offer.json`; the
self-updater end to end against a stubbed GitHub with a real re-signed copy of the app; and, with
`--disk-image`, an install onto a real FAT32 volume, the native eject, and no `._` files on it.

## Layout

| | |
|---|---|
| `Sources/Core/` | No AppKit. `Flow.swift` (the screens' state machine, `flow.py`), `Card.swift` (`g80card/card.py`, `templates.py`), `Package.swift` (`pkg.py`), `Index.swift`, `Crypto.swift` (minisign), `Sources.swift` (sources, download), `Recognize.swift`, `Plan.swift`, `Apply.swift` (+ the log), `Drives.swift` (DiskArbitration), `Zip.swift`, `HTTP.swift`, `Updater.swift` |
| `Sources/App/` | `main.swift` (menu, launch options), `MainWindow.swift` (the screens), `AutoUpdate.swift` (release-only wiring), `ScreenshotTour.swift` |
| `Tests/` | the test runner (`main.swift`, plain executable, no XCTest) |
| `Resources/` | `Info.plist.in`, `AppIcon.icns`; the build adds `spec/texts.json` and `g80installer/keys/default.pub` |

Each module names the reference file it mirrors; `feature:` tags tie the code to `PARITY.md` rows.

## Updates for what is on the card

After g80card writes a card, the app records each app's package (its `package.json`, as is) at
`g80apps/<id>/.package.json`. On the next visit the card screen compares those versions, and the system
version the car reported (or the one the card is armed with), against the sources, and lists what is newer
under **Updates are ready for your car** ("CarPlay: 1.1.0 → 1.2.0"); the main button then says **Update this
card**. Cards written before 0.4.0 have no record and show no app update until their next install.

![updates](../docs/screens/mac/10_card_updates.png)

## Self-updater (release builds)

In the style of [SleepPicker](https://github.com/VladislavEkimtcov/SleepPicker)'s `AutoUpdater`:

1. Immediately on launch, every 4 hours and on wake: `HEAD https://github.com/VladislavEkimtcov/g80-installer/releases/latest`
   without following the redirect. The `Location` (`…/releases/tag/v0.5.0`) names the newest version: no API
   call, no rate limit, no account. With no release yet GitHub sends `…/releases`, which means "nothing".
2. Newer than this app? `…/releases/download/v0.5.0/G80-Apps-macOS.zip` is downloaded in the background beside
   the app (`.G80 Apps.app.download`), unpacked with `ditto`, and checked: same bundle id, the version the tag
   says, a Mach-O executable, a valid code signature. Then it is staged as `.G80 Apps.app.new`.
3. The window's corner and the app menu say **Updating on restart (v0.4.0 -> v0.5.0)**.
4. On quit the running app becomes `.G80 Apps.app.old` and the new one takes its place; the next launch
   deletes `.old`. The download carries no quarantine flag, so the new version opens without Gatekeeper.
5. Nothing happens where the app cannot replace itself without a password (a standard account's
   `/Applications`, the DMG, App Translocation) or offline; it tries again later.

Developer builds (`mac/build.sh` without `--release`) compile stubs instead (`ENABLE_AUTO_UPDATE` unset), so a
copy run from a work tree never replaces itself. The release workflow uploads `G80-Apps-macOS.zip` under that
fixed name with every tag.
