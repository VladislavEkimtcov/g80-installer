# spec/: the contract between the reference and the ports

Exported from the Python reference by `python3 tools/parity.py --export` (do not edit by hand; CI runs
`--check-export`). Every implementation's tests read these files. See [`../PARITY.md`](../PARITY.md).

| | |
|---|---|
| `texts.json` | every user-visible string, from `g80installer/texts.py` |
| `cases/format_bytes.json`, `cases/semver.json` | generated cases |
| `cases/update.json` | the self-updater's cases (hand-written: the reference has no updater) |
| `vectors/source/` | a local source signed with the TEST key; reused by `--export` (zip bytes depend on zlib), rebuilt with `--fresh-source` |
| `vectors/card/` | `cases.json` + per case `before/` (the card), `before.txt`, `after.txt`: what `g80card.install_card` left, byte for byte |
