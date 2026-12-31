# Feature parity: the reference, Mac and Windows

G80 Apps has three implementations that share no code:

- **The Python reference** (`g80installer/` + `g80card` from `g80-platform`) is **for agents**: it is the oracle
  the ports are measured against and the test bed for new behaviour (CLI, fake drives, emulator dry runs). It is
  not what owners download.
- **The macOS port** (`mac/`, Swift + AppKit) and **the Windows port** (`windows/`, C# 5 + WPF on .NET Framework
  4.8) are **for people**: one download each, nothing else to install, published in GitHub Releases.

This file lists what each one does. `tools/parity.py` checks it against the code, and CI runs that check.

**How it works** (the same system as [broadsheet](https://github.com/VladislavEkimtcov/broadsheet)'s `PARITY.md`)

- Every user-visible feature has a row and a stable ID (`card.arm`). IDs never change, so
  `grep -rn "feature: card.arm"` finds the code in every implementation and `git log -S"feature: card.arm"` its
  history.
- The code marks where each feature starts with a comment: `# feature: card.arm` in Python,
  `// feature: card.arm` in Swift and C# (several IDs: `// feature: a, b`).
- **Behaviour with a right answer lives in [`spec/`](spec/)**, and every implementation's tests read the same
  files. Most of it is **exported from the reference** by `python3 tools/parity.py --export`, so the reference
  stays the oracle:
  - `spec/texts.json`: every user-visible string, verbatim from `texts.py`. The Mac app loads this file itself
    (copied into its Resources), so the wording cannot drift.
  - `spec/cases/*.json`: small cases (`format_bytes`, semver rules; `update.json` is hand-written, the
    self-updater has no reference).
  - `spec/vectors/source/`: a local source signed with the TEST key (core 1.5.0, CarPlay, Twenty Questions).
  - `spec/vectors/card/`: **byte-exact card layouts**. `g80card.install_card` ran on each `before/` card with
    the packages and arm action in `cases.json`; `after.txt` lists every folder and every file's SHA-256 and
    executable bit afterwards (or the refusal, card unchanged). A port passes when its card writer leaves the
    same bytes: first arm, re-arm, apps only, restore, stock, a power cut mid-disarm, CRLF `.ver`, LF XML,
    blank sticks, and four refusals.
  - `python3 tools/parity.py --check-export` fails when `spec/` is not what the reference makes now (CI).

**Statuses**

| | |
|---|---|
| ✅ | Done. The code must carry the ID's tag. |
| ⏳ | Owed: another implementation has it, this one doesn't yet. |
| ⚠️ | Divergent on purpose. Notes must say why. |
| — | Doesn't apply. Notes must say why. |

**When you change one implementation** (rules for people and agents, also in [AGENTS.md](AGENTS.md)): add or
update the row in the same commit. Port the change, or mark the others ⏳. A change to the reference's
behaviour is followed by `tools/parity.py --export`, and the ports' tests then show what they owe.
`tools/parity.py --diff origin/main` fails when some implementations' code changed, others' didn't and this
file didn't, unless a commit in the range has a `Parity: none` trailer (refactors and fixes that change
nothing a user sees). Otherwise add a trailer like `Parity: card.arm ref=✅ mac=✅ windows=⏳`.

Versions: one version for all (`g80installer/__init__.py`), one tag ships every port. Last full sync of the
reference, Mac and Windows: 0.5.0 (2026-12-20, the first release). Windows: every feature is in its code;
built with the in-box `csc` on Windows 10 IoT LTSC, its 316 checks pass there, the real window wrote and ejected
a USB stick (byte for byte what was there before, after a rebuild with the same apps), and a card it wrote ran
in the emulator (`windows/README.md`). Since 2026-12-20 Windows is **test later, not a priority**: a new feature
may ship with `windows=⏳`.

## Screens

| ID | Feature | Reference | Mac | Windows | Notes |
|---|---|---|---|---|---|
| `texts.all` | Every user-visible string, word for word (`spec/texts.json`) | ✅ | ✅ | ✅ | Mac reads the exported file at run time; Windows builds it into the exe |
| `ui.screens` | Welcome, insert, card, backup, sources, preparing, done, error: same contents, same order | ✅ | ✅ | ✅ | Reference: Tk. Mac: AppKit. Windows: WPF built in code (no XAML). Screenshots: `docs/screens/`, `docs/screens/mac/`, `docs/screens/windows/` |
| `ui.big_type` | Big type for older eyes: titles 24 pt, headings 20 pt, text and buttons 18 pt; Return presses the main button | ✅ | ✅ | ✅ | Windows: the same points (24/20/18 pt = 32/26.7/24 px at 100 %); checkboxes drawn 1.5x |
| `flow.insert_poll` | Looks for drives every second; one drive is picked by itself, several give a list | ✅ | ✅ | ✅ | Mac redraws the list only when it changes |
| `card.summary` | Card screen: kind, software version, what the car has, what the card has, notes (non-map SD/USB/unknown warning based on drive kind, interrupted update, map update removed the apps, software not tested), space needed, why Continue is off | ✅ | ✅ | ✅ | Apps on the card are named from the sources, else from their own `app.json` (a source with nothing listed showed raw ids before 0.4.0). From 0.6.0, non-map cards show an SD, USB, or generic warning based on `kind_hint` and SD cards use SD titles |
| `card.app_list` | App choices: the newest version the core allows; sorted alphabetically by name when no order preference exists (CarPlay ticked on map cards and SD cards, allowed with a warning on USB/unknown); apps on the card ticked; greyed only when a system update is needed | ✅ | ✅ | ✅ | From 0.6.0, `media: ["sd"]` no longer blocks or greys out CarPlay on non-map cards (a warning is shown instead). From 0.9.0, alphabetical default replaces CarPlay-first |
| `card.app_order` | App order: drag rows on the card screen to set the launcher tile order, or click Reset A-Z; saved to `g80apps/.order.json` (copy-first, verified), loaded back on re-inspect, kept by Remove Apps | ✅ | ✅ | ✅ | Cases: `spec/cases/app_order.json`. Requires `g80launcher >= 1.22.0` on the car to read `.order.json` and reorder via MENU. Windows: drag not tried by hand (headless tests and a screen tour only) |
| `card.eject_option` | "Eject after install" checkbox on the card screen (checked by default); unchecking skips ejecting after install or remove for the session | ✅ | ✅ | ✅ | Placed in the bottom bar next to Continue/Update; logs `eject_skipped` when unchecked |
| `flow.done` | Done screen: the update popup first, then the menu path, whenever the card ends up armed (also armed by an earlier run); "apps are ready" only for a card the car will not offer to update; apps on the card; the eject warning | ✅ | ✅ | ✅ | Rule in `spec/cases/update_offer.json` (`done_text`). Until 0.4.0 it followed this run's arm only, and said "ready" for a card still armed from before |
| `card.update_offer` | Updates: each app's installed version is recorded on the card (`g80apps/<id>/.package.json`); the card screen lists what is newer here ("CarPlay: 1.1.0 → 1.2.0", the system from the car's report or the card's arm) under "Updates are ready for your car", update rows say "v1.1.0 → v1.2.0", and the main button says "Update this card" | ✅ | ✅ | ✅ | Cases: `spec/cases/update_offer.json`. The record is the installer's own addition after g80card's install (card vectors unchanged); cards written before 0.4.0 or by the `g80card` CLI have none, so their apps show no update until the next install. Remove Apps keeps the recorded versions |
| `flow.errors` | Errors in plain words (source, download, write, verify, drive); Try again goes back a step; Save a report | ✅ | ✅ | ✅ | A write the system refuses (a locked card: "Read-only file system", "The media is write protected") is a write error, whose words name the lock switch; until 2026-12-17 it read "Something unexpected went wrong" |
| `flow.busy_close` | The window will not close while the card is being written or backed up | ✅ | ✅ | ✅ | Mac: also Quit (⌘Q). Windows: also signing out of Windows |
| `flow.fail_safe` | Fails gracefully: right before the first write the card is inspected again, and a swapped, pulled or now-full card is not written ("put it in again", back to the card picker); a failure nobody planned for in a background step ends on the error screen, never stuck on Preparing; any eject failure is only the eject warning; the computer does not go to sleep while the card is written | ✅ | ✅ | ✅ | Reference: background steps guarded (`_guarded`). Mac: Swift has no unplanned exceptions; no idle sleep while writing or backing up (`beginActivity`). Windows: workers guarded, a window that fails on an event never stops a write, crash handler (logged, plain words instead of the crash dialog), one window per person (a second start brings the first forward), no sleep while writing or backing up (`SetThreadExecutionState`) |
| `sources.screen` | Sources screen: the list, Remove for added ones, the third-party sources on offer, add by web address or folder | ✅ | ✅ | ✅ |  |

## Card and car

| ID | Feature | Reference | Mac | Windows | Notes |
|---|---|---|---|---|---|
| `drives.list` | Finds removable drives (SD cards, USB sticks) with name, size and kind | ✅ | ✅ | ✅ | Reference: `diskutil` plists / kernel32 / `/proc/mounts`. Mac: FileManager + DiskArbitration; network drives are left out from the mount table, before anything asks their server (0.5.1); disk images are left out unless `G80_ALLOW_DISK_IMAGES=1` (tests); `sd`, `sdhc`, `sdxc`, `microsd`, `mmc` count as SD (0.6.0). Windows: removable volumes, plus fixed ones on a USB, SD or MMC bus (some readers and USB disks say fixed, as Rufus and Etcher found), never the system drive; SD vs USB from the bus type; a drive is shown as "LABEL (E:)", as Explorer names it |
| `drives.eject` | Safe eject after the writes are synced and verified | ✅ | ✅ | ✅ | Mac: `DADiskUnmount` + `DADiskEject` (no `diskutil`); a slot that refuses the physical eject after the unmount counts as ejected. Windows: lock, dismount and eject the volume (`DeviceIoControl`); where Windows lets only Explorer do it, Explorer's own Eject verb (what the reference runs through PowerShell), then wait for the volume to go |
| `card.recognize` | Map card, apps stick, blank, magic card; the card's own software version (never our bumped one); refusals (magic card, our AppUpgrade without STATE, two `.ver` files) | ✅ | ✅ | ✅ | `spec/cases/card_kind.json`. From 0.8.2, `Bin/AppNavi` alone makes a map card, so one made by G80 Map Trimmer (no update files) counts |
| `car.report` | Reads the car's newest `g80probe/` report: what the car runs now | ✅ | ✅ | ✅ |  |
| `plan.version_gate` | Arms the card only when the car needs the core (not set up, restored, older launcher or shell); an already-armed card is not armed again; requires.core checked | ✅ | ✅ | ✅ |  |
| `plan.space` | Space check: package sizes plus the largest `min_free_mb` | ✅ | ✅ | ✅ |  |
| `card.arm` | Writes the card: `g80apps/` swapped as a whole (Documents untouched), our AppUpgrade, STATE | ✅ | ✅ | ✅ | Vectors: `spec/vectors/card`. Windows compares them without the executable column: FAT and Windows keep no executable bit (the car's mount decides) |
| `card.stash` | First arm stashes the card's own AppUpgrade, XML and `.ver`; re-arm checks them against STATE; a power cut mid-disarm is mended | ✅ | ✅ | ✅ | Vectors: `map_rearm`, `disarming_rearm`, `refuse_stash_lost` |
| `card.copy_first` | Copy first, then move or delete: every file goes to a temp file beside it, is read back and only then replaces the target (read back again); the card's own AppUpgrade, XML and `.ver` are copied into the stash and checked against their hashes before the originals go; the new `g80apps/` replaces the old one only after every file reads back, and the old one is deleted only when the folder in place matches file for file (else it goes back); a run cut off mid-swap gets `g80apps.old` put back, never deleted; an old stash is deleted only when every file in it is also at the card root (else refused, before anything changes); backups are checked file for file | ✅ | ✅ | ✅ | Reference: `g80card` (g80-platform spec 90 §3.4; it used to rename into the stash and delete `g80apps.old` at every start, which after a run cut off mid-swap was the only copy of the apps and the stash) plus the installer's own writes (`.package.json` records, kept app folders) through `g80card.write_file_copy_first`. The end result is byte for byte the same (`spec/vectors/card` unchanged); temp files are named `._g80w_*`, which the card writer already ignores and sweeps. Read-backs go through the system cache |
| `card.ver_patch` | XML version raised by one (width and line ends kept); `.ver` CRC and size patched, every other byte and line end kept | ✅ | ✅ | ✅ | Vectors: `crlf_ver`, `lf_xml_cp_off`. Mac works on the `.ver` bytes, so invalid UTF-8 there is kept, not dropped as the reference's `errors="ignore"` would |
| `card.templates` | A blank stick gets root files made from the core's SUPPORTED line | ✅ | ✅ | ✅ | Vector: `blank_stick_arm` |
| `apply.verify` | After a sync, every written file is read back and its SHA-256 checked | ✅ | ✅ | ✅ |  |
| `apply.sync` | Flushes only the volume it writes, so a slow or sleeping network drive on the computer does not hold up the card (0.5.1) | ✅ | ✅ | ✅ | Reference: `g80card.sync_volume`. macOS `sync_volume_np` with FULLSYNC and WAIT (the card's own write cache, too), Linux `syncfs`; a whole-system `sync()` only where the file system has no such call. It took 20 s to 2 min per step with a slow SMB drive mounted, 0.02 s now. Windows always flushed file by file |
| `apply.clean_dot_files` | Removes `._*` files at the root and under `g80apps/` | ✅ | ✅ | ✅ | Mac: until 0.8.0 the sweep found none on a FAT card, because `FileManager.contentsOfDirectory` leaves `._` names out there, and the car then refused the card ("NO CHANGE MADE", g80-platform issue 2); since 0.8.1 it lists with `readdir`. The `--disk-image` test puts such files on a real FAT32 volume |
| `card.remove` | Remove Apps from my car: arm restore, the apps on the card kept | ✅ | ✅ | ✅ |  |
| `card.factory_block` | "Block this card's Genesis software update" on the card screen, ticked by default, shown only for a card that carries one: the card's own manifest gets an old version (`...000`, 2000-01-01), so the car never offers it, also after the car has put the card's files back; the original is kept as `.g80_factory_upgrade.xml` and unticking restores it byte for byte. Unticked: a warning here and on the done screen | ✅ | ✅ | ✅ | Cases: `spec/cases/factory_block.json`. Taken off before `g80card.install_card` (our own offer is made from the card's version) and put on after it. An installer before 0.9.0 does not know the block: on a blocked card its offer stays grey in the car. Reference CLI: `factory-update <card> block` or `allow` |
| `card.backup` | Back up the whole card to a folder (not inside the card) | ✅ | ✅ | ✅ |  |
| `report.zip` | Save a report: installer logs and the card's `g80probe/` | ✅ | ✅ | ✅ |  |

## Sources and downloads

| ID | Feature | Reference | Mac | Windows | Notes |
|---|---|---|---|---|---|
| `crypto.minisign` | minisign signatures (`ED` BLAKE2b-512 prehash and `Ed`), Ed25519, key id | ✅ | ✅ | ✅ | Vectors: `g80-platform/tests/vectors/index`. Mac: CryptoKit Ed25519/SHA-2, BLAKE2b in Swift |
| `sources.default` | The owner's source built in, with its key (`4CA5B5A71BCCD352`) | ✅ | ✅ | ✅ | Mac bundles `g80installer/keys/default.pub`. The address is `https://VladislavEkimtcov.github.io/g80-source/`, spelled exactly so (the owner's name). Addresses are compared with the host in any case (host names ignore case, paths do not): `spec/cases/source_key.json` |
| `sources.tofu` | Adding a source: its name and key id shown, "I trust this source" tick, key pinned; a pinned source signed by another key is refused | ✅ | ✅ | ✅ | `sources.json` is the same file in the same folder as the reference (Mac: `~/Library/Application Support/G80 Apps`, Windows: `%APPDATA%\G80 Apps`) |
| `sources.third_party` | Third-party sources (0.8.0): the default source's signed list (`community.json`), all off; each with who made it, "View code" and "Turn on", which checks the source against the key in the list, warns that nobody reviewed the code and asks for the trust tick. A list that does not load is one line on the screen | ✅ | ✅ | ✅ | g80-platform spec 91 §5, vectors `g80-platform/tests/vectors/community`. Reference CLI: `sources listed`, `sources enable <url>`. With `--source` the list comes from that source (tests, screenshots) |
| `sources.first_wins` | A package id belongs to the first source that lists it, the default source first: an added source cannot replace the system or CarPlay by claiming a higher version (0.8.0); an app from an added source says so on the card screen | ✅ | ✅ | ✅ | Cases: `spec/cases/package_owners.json`. Until 0.7.0 the highest version won, from any source |
| `sources.skip_failed` | An added source that does not load or verify is left out and named on the card screen, with what Continue does to its apps (0.8.0) | ✅ | ✅ | ✅ | Until 0.7.0 one dead source ended on the error screen. The default source must still load |
| `download.verify` | Packages fetched over HTTPS (or from a local source), size-capped, checked against the signed index's SHA-256, kept in a cache by hash, re-checked before use | ✅ | ✅ | ✅ |  |

## The app itself

| ID | Feature | Reference | Mac | Windows | Notes |
|---|---|---|---|---|---|
| `update.self` | Release builds update themselves: `HEAD /releases/latest` (no API, no rate limit) immediately on launch, every 4 h and on wake; the new build downloaded and checked in the background; "Updating on restart (vA -> vB)"; swapped on quit | — | ✅ | ✅ | Cases: `spec/cases/update.json`. The reference runs from source (agents). Mac: asset `G80-Apps-macOS.zip`, staged as `.G80 Apps.app.new` beside the app, checked (bundle id, the tag's version, Mach-O, code signature); off where the app's folder is not writable without a password. Windows: asset `G80-Apps-Windows.exe`, staged as `<exe>.new` beside the running exe (Windows renames a running program but cannot delete it), checked (a .NET program with this app's assembly name and the tag's version), swapped on exit or sign-out; off where the exe's folder is not writable. Developer builds have no updater |
| `dev.fake_drives` | `--fake-drives`, `--source`, `--config-dir` for safe runs without a card | ✅ | ✅ | ✅ |  |
| `dev.screenshots` | Screenshots of every screen from fixtures | ✅ | ✅ | ✅ | Reference: `tools/screenshots.py`. Mac: `mac/tools/screenshots.sh` (`--screenshot-tour`). Windows: `windows/tools/screenshots.py` (`--screenshot-tour`, run on Windows) |
| `ref.cli` | Command line: list-drives, inspect, sources, install, remove, report | ✅ | — | — | For agents and tests; people use the window |
