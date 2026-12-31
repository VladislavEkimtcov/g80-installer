# G80 Apps Installer

Desktop installer for macOS and Windows that prepares a Genesis G80 (2017–2020, 9.2" screen) map SD card or a USB stick with homebrew apps using `g80card` from `g80-platform`.

Also works on a 2016 Hyundai Genesis 3.8 Ultimate AWD (US, 9.2" screen, software `DH16MY.USA.SOP.11.031`):
[an owner reported](https://github.com/VladislavEkimtcov/g80-platform/issues/1#issuecomment-8223490413) a normal install with the Windows app 0.7.0, no changes needed.

Works with the official **November 2026 navigation update**: its system files are the same as before, only the map and the navigation program are new ([details](https://github.com/VladislavEkimtcov/g80-platform#the-november-2026-update)). Put the official update on the card first, then the apps: the updater erases the card.

**Keep the Genesis update off your car.** A map card also carries Genesis's own system update. The car offers it when it is the same as or newer than what the car has, and installing it could remove your apps. From 0.9.0 the installer blocks that update (ticked on the card screen; untick it if you do want the update). Maps are not affected, and it can be undone. Use 0.9.0 or later on a blocked card: with an older installer the car will not offer the Apps update.

**Card full?** [G80 Map Trimmer](https://github.com/VladislavEkimtcov/G80MapTrimmer) (Mac, Windows) keeps only the part of the map you drive in, so the rest of the SD card is free for apps and music. Trim first, then add the apps. (Up to 0.8.1 the installer calls a freshly trimmed card "not a map card"; go on anyway, and check that CarPlay is ticked.)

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
3. On a Mac, the download opens a window: drag **G80 Apps** onto **Applications**, then open it from there.

   <img src="docs/screens/cant-open/mac_0_dmg_window.png" alt="Drag G80 Apps onto Applications" width="400">

**Questions or problems?** Post in the forum thread where you found G80 Apps. If something went wrong, use
**Save a report** in the app and attach the file it saves. Contributing code: [CONTRIBUTING.md](CONTRIBUTING.md).

## The Python reference (for agents)

Everything from here down is the reference implementation: what agents run, test and measure the ports
against. People use the apps above.

## Apps from other people

**Sources** lists third-party sources: apps made by other people, each off until you turn it on. Nobody has
reviewed their code for you, and an app can change anything in the car, so read the code first (**View code**)
or ask someone you trust to. An added source can never replace the system or an app of the built-in source.

Made an app? [Get your source listed](https://github.com/VladislavEkimtcov/g80-source#get-your-source-listed).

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
python3 -m g80installer sources listed          # third-party sources on offer (all off)
python3 -m g80installer sources enable <url>    # turn one on, with the key from the list
python3 -m g80installer sources remove <url>
python3 -m g80installer available [--source <url>]
python3 -m g80installer install <mount> (--source <url> | --local <folder>) <id>... [--no-eject] [--yes]
python3 -m g80installer remove <mount> (--source <url> | --local <folder>) [--no-eject] [--yes]
python3 -m g80installer report <mount> <out.zip>
```

Without `--yes`, `install` and `remove` print the full plan (including warnings and blockers) and prompt `y/N` before touching the card.

## Build it yourself

The releases are the native apps: `mac/build.sh --release` (see [mac/README.md](mac/README.md)) and
`windows\build.cmd --release` (see [windows/README.md](windows/README.md)). The Python reference is run from
source (above); it is not packaged.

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
