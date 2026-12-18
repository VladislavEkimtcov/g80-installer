# G80 Apps for Windows (native port)

What Windows owners download: one `.exe`, C# 5 + WPF on the .NET Framework 4.8 that Windows 10 and 11 already
carry. Nothing to install, no administrator prompt (`asInvoker`), under 1 MB. It prepares the car's map SD card
or a USB stick exactly as the Python reference does: the same screens and words, and the same bytes on the card
(checked against `spec/`, see [`../PARITY.md`](../PARITY.md)).

**Status (2026-12-17): runs on Windows.** On the IoT-minimal test box (Windows 10 IoT Enterprise LTSC 21H2,
nothing installed) `build.cmd` builds with the in-box `csc` and all 287 checks pass (the spec, the 14 card layouts,
the screens headless, the self-updater end to end against real builds), three runs in a row. The real window,
driven through UI Automation as the signed-in non-admin user, found the USB stick by itself, loaded the owner's
live source, offered the system update, wrote and re-checked the stick (27 files) and ejected it. A card written
by this code also ran in the emulator (`tools/emulator_dryrun.sh --native-windows`). Not yet tried: an SD card in
a card reader (only a USB stick so far), the SmartScreen screenshots for `docs/cant-open.md`, and the release
workflow shipping this exe. Screens: [`../docs/screens/windows/`](../docs/screens/windows/).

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

## Self-updater (release builds)

SleepPicker's `AutoUpdater.cs`, made testable (`src/Core/Updater.cs`):

1. 30 s after launch, every 4 hours and when the PC wakes: `HEAD https://github.com/VladislavEkimtcov/g80-installer/releases/latest`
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
