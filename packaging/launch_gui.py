"""PyInstaller entry point for G80 Apps."""

import sys

from g80installer.cli import main


if __name__ == "__main__":
    raise SystemExit(main())
