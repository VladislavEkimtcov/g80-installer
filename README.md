# G80 Apps Installer

Desktop installer for macOS and Windows that prepares a Genesis G80 (2017–2020, 9.2" screen) map SD card or a USB stick with homebrew apps using `g80card` from `g80-platform`.

**Status:** Core library, CLI (T3.1), and Tk desktop GUI (T3.2). Unsigned desktop release builds (`.dmg` / Windows installer `.exe`) with bypass instructions come in **T3.3**.

## Requirements

- Python >= 3.9 with Tkinter (`tkinter`) for the desktop GUI (release builds will target Python 3.12), standard library only.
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

You can also point the GUI at a local signed source folder with `--source /path/to/source`. When packaged as a frozen desktop app, starting with no arguments opens the GUI directly.

## CLI Usage

```bash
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

## Tests

All tests run offline against synthetic cards and fake OS drive outputs:

```bash
python3 -m unittest discover -s tests
```
