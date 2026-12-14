"""Entry point for ``python3 -m g80installer``."""

import sys

from .cli import main


if __name__ == "__main__":
    raise SystemExit(main())
