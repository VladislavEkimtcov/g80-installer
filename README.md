# G80 Apps Installer

Desktop installer for macOS and Windows that prepares a Genesis G80 (2017–2020, 9.2" screen) map SD card or a USB stick with homebrew apps using `g80card` from `g80-platform`.

**Status:** Core library and CLI (T3.1), Tk desktop GUI (T3.2), and unsigned release builds (T3.3: macOS `.app`/`.dmg` and Windows `.exe` via CI).

The shipped installer is being rewritten to rely on native OS capability — a single self-contained Windows
`.exe` (C# / WPF, no Python runtime) and a native macOS app — so a non-technical owner can download and run it
with nothing else installed. The remaining work and the rules are in **[docs/native-ports.md](docs/native-ports.md)**;
the current Python app stays the reference and test oracle.

## Download and open

1. Download the latest release from GitHub Releases:
   - **macOS (Apple Silicon):** `G80-Apps-Installer-<version>.dmg`
   - **Windows 11:** `G80-Apps-Installer-<version>-windows.zip`
2. Because the app is open-source and **not code-signed** with a paid developer certificate (macOS builds are ad-hoc signed so Apple Silicon Macs can run them), your OS will ask you to allow it the first time.
   See **[Can't open G80 Apps?](docs/cant-open.md)** for step-by-step instructions on macOS 15+ and Windows 11.

## Requirements (running from source)

- Python >= 3.9 with Tkinter (`tkinter`) for the desktop GUI (release builds target Python 3.12), standard library only.
- `g80card` from `g80-platform` (at the commit pinned in `PLATFORM_REF`), resolved in order:
  1. An already-importable `g80card` (bundled in frozen builds)
  2. `$G80_PLATFORM/g80card`
  3. `../g80-platform/g80card`

## Desktop GUI Usage

Start the desktop window from source:

```bash
python3 -m g80installer gui
```

To test safely without touching real drives (every subfolder looks like a removable drive, and eject only logs):

```bash
python3 -m g80installer gui --fake-drives /path/to/test-drives
```

You can also point the GUI at a local signed source folder with `--source /path/to/source`. When packaged as a frozen desktop app, starting with no arguments opens the GUI directly, and `--fake-drives` / `--source` can be passed directly to the app binary.

## CLI Usage

```bash
python3 -m g80installer --version
python3 -m g80installer --help
python3 -m g80installer list-drives
python3 -m g80installer inspect <mount>
python3 -m g80installer sources
python3 -m g80installer sources add <url>
python3 -m g80installer sources remove <url>
python3 -m g80installer available [--source <url>]
python3 -m g80installer install <mount> (--source <url> | --local <folder>) <id>... [--no-eject] [--yes]
python3 -m g80installer remove <mount> (--source <url> | --local <folder>) [--no-eject] [--yes]
python3 -m g80installer report <mount> <out.zip>
```

Without `--yes`, `install` and `remove` print the full plan (including warnings and blockers) and prompt `y/N` before touching the card.

## Build it yourself

Release packages use PyInstaller in `onedir` mode (`G80 Apps.app` on macOS, `G80 Apps/` zipped on Windows). `onedir` is used rather than `onefile` because `onefile` unpacks Python and Tcl/Tk into a temporary folder on every launch, adding startup delay and extra Windows Defender/SmartScreen checks.

1. Check out `g80-platform` at the commit pinned in `PLATFORM_REF` next to this repo (`../g80-platform`), or set `G80_PLATFORM=/path/to/g80-platform`.
2. Ensure Python 3.12 (with `tkinter`) is installed. Build tools (`pyinstaller`) are installed into a temporary virtualenv under `$TMPDIR` (`%TEMP%` on Windows) so your global Python stays clean.
3. On **macOS**:
   ```bash
   ./packaging/build_mac.sh
   ```
   This generates the app icon (`tools/make_app_icon.py`), builds `dist/G80 Apps.app` (ad-hoc signed), checks `codesign -dv`, and writes `dist/G80-Apps-Installer-<version>.dmg` with an `/Applications` link.
4. On **Windows 11 (PowerShell)**:
   ```powershell
   .\packaging\build_windows.ps1
   ```
   This builds `dist\G80 Apps\G80 Apps.exe` (windowed, no console) and archives it to `dist\G80-Apps-Installer-<version>-windows.zip`.

## Tests

All tests run offline against synthetic cards and fake OS drive outputs:

```bash
python3 -m unittest discover -s tests
```
