import os as _os

# Keep every test offline: the bundled default key is real, so the default source would be fetched from
# GitHub Pages. Tests use a placeholder instead (sources.default_pubkey_path).
_os.environ.setdefault(
    "G80_DEFAULT_PUBKEY_FILE",
    _os.path.join(_os.path.dirname(_os.path.abspath(__file__)), "fixtures", "default_placeholder.pub"),
)
