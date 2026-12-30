# G80 Apps for Windows (native port)

What Windows owners download: one `.exe`, C# 5 + WPF on the .NET Framework 4.8 that Windows 10 and 11 already
carry. Nothing to install, no administrator prompt (`asInvoker`), under 1 MB. It prepares the car's map SD card
or a USB stick exactly as the Python reference does: the same screens and words, and the same bytes on the card
(checked against `spec/`, see [`../PARITY.md`](../PARITY.md)).

**Priority (owner, 2026-12-20): test later, not a priority.** The exe ships as it is; new behaviour lands in
the reference and the Mac app first, and this port may owe it (`⏳` in `PARITY.md`) for a while. The open tests
below wait until there is time or a Windows owner.

**Status (2026-12-17): runs on Windows.** On the IoT-minimal test box (Windows 10 IoT Enterprise LTSC 21H2,
nothing installed) `build.cmd` builds with the in-box `csc` and all 287 checks pass (the spec, the 14 card layouts,
the screens headless, the self-updater end to end against real builds), three runs in a row. The real window,
driven through UI Automation as the signed-in non-admin user, found the USB stick by itself, loaded the owner's
live source, offered the system update, wrote and re-checked the stick (27 files) and ejected it. A card written
by this code also ran in the emulator (`tools/emulator_dryrun.sh --native-windows`). The release workflow ships
this exe as `G80-Apps-Windows.exe` (the download and the updater's asset). Not tried: an SD card in a card reader
(the one laptop slot we had is dead; the SD-specific traps are covered from other projects' experience, see
"Writing SD cards and sticks on Windows: gotchas" below), and the SmartScreen screenshots for `docs/cant-open.md` (placeholders there). Screens: [`../docs/screens/windows/`](../docs/screens/windows/).

The first Windows run found one thing the Mac could not: another program (Defender, the indexer) holding a
just-written file made an open fail with a sharing violation. Files are now opened with the sharing Python uses,
and opens, renames and deletes retry for up to 5 s on a sharing violation (`FS.Retry`).

- Writes only to the card, `%APPDATA%\G80 Apps` (sources, cache, log: the same files the reference uses on
  Windows), `Documents` when asked (backup, report), and its own folder when it updates itself.
- Not code-signed: the first open goes through SmartScreen's *More info → Run anyway*
  ([`../docs/cant-open.md`](../docs/cant-open.md)). Updates it installs itself carry no Mark of the Web, so
  SmartScreen does not ask again.

## Build and test (on Windows)

```cmd
windows\build.cmd              rem developer build (no self-updater) + the tests
windows\build.cmd --release    rem self-updater on, the tests, then dist\G80-Apps-Windows.exe
windows\build.cmd --no-test
```

Only what Windows ships: `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` (C# 5) and the WPF assemblies
beside it. No MSBuild project, no NuGet, no SDK. Out: `build\windows\G80-Apps-Windows.exe`,
`build\windows\g80tests.exe`. The tests read `..\spec` and `g80-platform` beside this repo (or `G80_PLATFORM`);
one flow test signs an empty source with the platform's Python code and is skipped where there is no Python.

### Checking a Windows PC (checklist)

1. `windows\build.cmd`: ends with `BUILD OK` (about 290 checks pass).
2. Fake drives, no card needed: `python windows\tools\screenshots.py` builds the fixtures, walks every screen
   and saves `docs\screens\windows\*.png` (also a quick look at every screen).
3. The real thing: run `build\windows\G80-Apps-Windows.exe`, put in a card or stick: it is listed as
   "LABEL (E:)" with SD card or USB stick; the card screen; Continue writes it; the done screen; the drive is
   gone from Explorer (ejected; a stick needs unplugging and plugging in again before Windows sees it again).
   `%APPDATA%\G80 Apps\installer.log` has the run.
4. SmartScreen: a downloaded copy (with the Mark of the Web) shows *Windows protected your PC*; screenshots for
   `docs/cant-open.md`.

### Off Windows (developers)

```sh
dotnet build windows/dev/tests && dotnet windows/dev/tests/bin/Debug/net8.0/g80tests.dll --repo .
dotnet build windows/dev/app -p:AppVersion=0.4.0            # the real WPF exe, compiled for .NET Framework 4.8
tools/emulator_dryrun.sh --native-windows                   # the car's own installer runs a card this code wrote
```

The core has no Windows calls on its test paths, so it runs on .NET 8 on a Mac; the window, the drive list and
the eject are Windows-only.

## Layout

| | |
|---|---|
| `src/Crypto/` | Ed25519 verify, BLAKE2b-512, minisign (step 1) |
| `src/Core/` | No WPF. `Flow.cs` (the screens' state machine, `flow.py`), `Card.cs` (`g80card/card.py`, `templates.py`), `Package.cs` (`pkg.py`), `Index.cs`, `Sources.cs` (sources, download), `Recognize.cs`, `Plan.cs`, `Apply.cs` (+ the log), `Drives.cs` (DriveInfo, DeviceIoControl, Explorer's Eject), `Zip.cs` (+ hashes, CRC-32), `Json.cs` (Python's json rules), `Http.cs`, `Updater.cs`, `Texts.cs`, `Util.cs` |
| `src/App/` | `Program.cs` (launch options), `MainWindow.cs` (the screens, WPF in code), `FolderPicker.cs`, `AutoUpdate.cs` (release-only wiring), `ScreenshotTour.cs` |
| `tests/` | the test runner (plain console program, no test framework) |
| `Resources/` | `app.manifest` (asInvoker, per-monitor DPI), `G80Apps.ico`; the build adds `spec/texts.json` and `g80installer/keys/default.pub` into the exe |
| `dev/` | dotnet SDK projects for developers off Windows (not the shipped build) |
| `tools/screenshots.py` | fixtures + `--screenshot-tour` (developer machines) |

Each module names the reference file it mirrors; `// feature:` tags tie the code to `PARITY.md` rows. The Mac
port (`../mac/Sources/Core/`) is the same reading of the reference in Swift; the two are kept close.

## Differences from the Mac port

- The card vectors are compared without the executable column: FAT and Windows keep no executable bit.
- A drive shows as "LABEL (E:)" (as Explorer names it). SD or USB comes from the storage bus type.
- Eject: lock, dismount and eject the volume; where Windows lets only Explorer do that, Explorer's own Eject
  verb, then wait until the volume is gone. A slot that cannot push the card out counts as ejected once the
  volume is dismounted.
- Backups leave out `System Volume Information` (Windows' own folder on every FAT volume).

## Writing SD cards and sticks on Windows: gotchas (and what this app does)

Collected from other Windows card and stick writers (Rufus, balenaEtcher's drivelist, Raspberry Pi Imager),
Microsoft's documentation and what the first runs on Windows showed (2026-12-17). Only a USB stick has been
tested on real Windows so far; the laptop's built-in SD slot did not work.

| Gotcha | What this app does |
|---|---|
| **The lock switch.** A full-size SD card (or a microSD adapter) with its slider on LOCK refuses every write ("The media is write protected"). | The refusal reaches the person as `err_write`, which says to check the lock switch (the reference and the Mac app do the same since this change; before, it read "Something unexpected went wrong"). Nothing on the card has changed by then. |
| **Removable or fixed.** `GetDriveType` says *removable* for most card readers and sticks, but some USB card readers and USB disks say *fixed*; Rufus and Etcher's drivelist decide by the storage bus instead. | Lists removable volumes and fixed ones whose bus is USB, SD or MMC (`IOCTL_STORAGE_QUERY_PROPERTY`), never the drive holding Windows, Program Files or the person's folders. SD or USB on the drive button comes from the same bus type. |
| **Another program holds a file.** Defender, the search indexer or Explorer's preview opens a file just written; an exclusive open, rename or delete then fails with a sharing violation. | Opens with the sharing flags Python uses and retries opens, renames and deletes for up to 5 s (`FS.Retry`). Found on the first Windows run. |
| **The volume will not lock.** `FSCTL_LOCK_VOLUME` fails while any handle is open (an AutoPlay or Explorer window on the card, a scanner); a standard user may be refused write access to the volume. | Retries the lock for 10 s, opens the volume read-only when write access is refused (enough to lock, dismount and eject), and falls back to Explorer's own Eject verb; if that fails too the done screen says to eject it by hand (`done_eject_warning`). Never forces a dismount over open handles. |
| **Ejected means gone.** After an eject a USB stick (and some readers) report "No Media" until unplugged; `pnputil /restart-device` does not bring it back. | Expected: the card goes to the car next. For test boxes: replug it. |
| **"System Volume Information".** Windows adds this folder to every FAT volume it mounts. | Left alone on the card (the car ignores it); a backup leaves it out. |
| **FAT32 above 32 GB.** Explorer and Disk Management will not format FAT32 above 32 GB and pick exFAT; the car's map card is FAT32. | The app never formats. The car does not mount an exFAT card in the SD slot (g80-platform docs/06, "Card size"); an exFAT USB stick is untested. |
| **Controlled folder access.** With Windows Security's ransomware protection on, an app that is not allowed may not write to `Documents` (where backups and reports go by default). | The backup or report fails with the plain error; choosing another folder, or allowing the app in Windows Security, gets past it. |
| **Power cut or pulled card mid-write.** | Copy first (`card.copy_first`): every file is written to a temp file beside it, read back, and only then put in place; the card's own files are copied into the stash and checked before the originals are deleted; the new `g80apps/` takes over only after every file reads back, and the old one is deleted only after the folder in place matches it; a run cut off mid-swap gets the old folder back on the next run. Every step leaves either the old file or the new one. |
| **Something nobody thought of.** | Fails gracefully (`flow.fail_safe`): the card is inspected again right before the first write (a swapped, pulled or now-full card is not written: "put it in again"); a failure in a background step ends on the error screen, never stuck on Preparing; a window failing to show an event never stops a write; anything else is logged and shown in plain words instead of the crash dialog; one window at a time (a second start brings the first forward, so two copies never write one card); the PC does not sleep while writing or backing up. Every write is re-read and checked before the eject, so a card that was written wrong is reported, not handed to the car. |
| **SmartScreen and Mark of the Web.** A downloaded, unsigned exe gets *Windows protected your PC*. | `docs/cant-open.md`; updates the app downloads itself carry no Mark of the Web. |

Sources: [Rufus usage notes](https://www.github.com/pbatard/rufus/wiki/Usage-Notes),
[Rufus: UFD vs HDD detection](https://gitdab.com/nerd/rufus/commit/d298c2918bfe6e6c0182ed4fe490f698495a4d5f),
[GetDriveType](https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-getdrivetypew),
[drivelist (Etcher)](https://npmjs.com/package/drivelist),
[FSCTL_LOCK_VOLUME](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_lock_volume),
[FSCTL_DISMOUNT_VOLUME](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_dismount_volume),
[flush, lock, dismount and eject (CodeProject)](https://www.codeproject.com/Articles/259577/How-to-flush-a-storage-volumes-t),
[Raspberry Pi Imager](https://www.raspberrypi.com/documentation/computers/imager.html),
[controlled folder access](https://learn.microsoft.com/en-us/defender-endpoint/controlled-folder-access-overview).

## Self-updater (release builds)

SleepPicker's `AutoUpdater.cs`, made testable (`src/Core/Updater.cs`):

1. Immediately on launch, every 4 hours and when the PC wakes: `HEAD https://github.com/VladislavEkimtcov/g80-installer/releases/latest`
   without following the redirect; the `Location` names the newest version (`spec/cases/update.json`).
2. Newer? `…/releases/download/v0.5.0/G80-Apps-Windows.exe` is downloaded beside the running exe as
   `<exe>.download`, checked (a .NET program, this app's assembly name `G80-Apps-Windows`, the tag's version),
   then staged as `<exe>.new`.
3. The window's corner says **Updating on restart (v0.4.0 -> v0.5.0)**.
4. On exit or sign-out the running exe becomes `<exe>.old` (Windows can rename a running program) and the new
   one takes its name; the next start deletes `.old`.
5. Nothing happens where the exe's folder is not writable for this user (Program Files) or offline.

Developer builds (`build.cmd` without `--release`) compile stubs, so a copy run from a work tree never replaces
itself. The release must upload `G80-Apps-Windows.exe` under that fixed name with every tag.
