# G80 Apps Installer

Desktop installer for macOS and Windows that prepares a Genesis G80 (2017–2020, 9.2" screen) map SD card or a USB stick with homebrew apps using `g80card` from `g80-platform`.

## Who uses what

| | For | What it is |
|---|---|---|
| **macOS app** ([`mac/`](mac/README.md)) | **people** | native Swift/AppKit app, nothing else to install, updates itself from GitHub Releases. **Ready.** |
| **Windows app** ([`windows/`](windows/README.md)) | **people** | native C#/WPF `.exe` on the .NET Framework 4.8 that Windows ships. Runs on Windows 10 and 11 (tested on Windows 10 IoT LTSC 2021 and a Windows 10 laptop); the release workflow ships it as `G80-Apps-Windows.exe`. |
| **Python reference** (`g80installer/`, this README's CLI and GUI sections) | **agents** | the oracle and test bed: CLI, fake drives, the emulator dry run. Not what owners download. |

The three share no code. They stay in lockstep through [`PARITY.md`](PARITY.md) (one row per feature, tagged in
each codebase, checked by `tools/parity.py` in CI) and [`spec/`](spec/): every user-visible string, small
cases, a signed TEST source and byte-exact card layouts, exported from the reference and read by every
port's tests. The remaining Windows work and the rules: **[docs/native-ports.md](docs/native-ports.md)**.

## Download and open

1. Download the latest release from GitHub Releases:
   - **macOS (Apple Silicon and Intel, macOS 11+):** `G80-Apps-Installer-<version>.dmg` (the native app; it
     updates itself after that, from `G80-Apps-macOS.zip` in the newest release)
   - **Windows 10 and 11:** `G80-Apps-Windows.exe` (the native app, one file; it updates itself after that)
2. Because the app is open-source and **not code-signed** with a paid developer certificate (macOS builds are ad-hoc signed so Apple Silicon Macs can run them), your OS will ask you to allow it the first time. (Mac updates it installs itself do not ask again.)
   See **[Can't open G80 Apps?](docs/cant-open.md)** for step-by-step instructions on macOS 15+ and Windows 10 and 11.

## The Python reference (for agents)

Everything from here down is the reference implementation: what agents run, test and measure the ports
against. People use the apps above.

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

The releases are the native apps: `mac/build.sh --release` (see [mac/README.md](mac/README.md)) and
`windows\build.cmd --release` (see [windows/README.md](windows/README.md)). The steps below package the Python
reference with PyInstaller in `onedir` mode (`G80 Apps.app` on macOS, `G80 Apps/` zipped on Windows), for
comparison only: neither is released any more. `onedir` is used rather than `onefile` because `onefile` unpacks Python and Tcl/Tk into a temporary folder on every launch, adding startup delay and extra Windows Defender/SmartScreen checks.

1. Check out `g80-platform` at the commit pinned in `PLATFORM_REF` next to this repo (`../g80-platform`), or set `G80_PLATFORM=/path/to/g80-platform`.
2. Ensure Python 3.12 (with `tkinter`) is installed. Build tools (`pyinstaller`) are installed into a temporary virtualenv under `$TMPDIR` (`%TEMP%` on Windows) so your global Python stays clean.
3. On **macOS** (a packaged reference for comparison only; it is not released any more):
   ```bash
   ./packaging/build_mac.sh
   ```
   This generates the app icon (`tools/make_app_icon.py`), builds `dist/G80 Apps.app` (ad-hoc signed), checks `codesign -dv`, and writes `dist/G80-Apps-Installer-<version>.dmg` with an `/Applications` link: the same name as the native release, so keep them apart.
4. On **Windows 11 (PowerShell)** (a packaged reference for comparison only; it is not released any more):
   ```powershell
   .\packaging\build_windows.ps1
   ```
   This builds `dist\G80 Apps\G80 Apps.exe` (windowed, no console) and archives it to `dist\G80-Apps-Installer-<version>-windows.zip`.

## Tests

All tests run offline against synthetic cards and fake OS drive outputs:

```bash
python3 -m unittest discover -s tests
python3 tools/parity.py --check-export   # PARITY.md tags + spec/ still what the reference makes
mac/build.sh                             # the native macOS port and its tests
```

What a developer needs, and nothing more: this repo with `g80-platform` beside it (at `PLATFORM_REF`, or
`G80_PLATFORM=...`), Python 3.9+ (standard library only), and for `mac/` Xcode or the Command Line Tools
(`swiftc`). The Windows port builds with what Windows ships (`windows/build.cmd`). No package managers.
