# g80-installer: what lives here

Belongs here: the desktop app (core drive detection, card recognition, source verification, planning, apply/verify, eject, CLI, and GUI) that prepares Genesis G80 map SD cards and USB sticks.

Does NOT belong here -> goes to:

| What | Repo |
|---|---|
| car research, excursions, probe logs, OEM files | `g80-lab` (private) |
| SDK, launcher, shell, card format, emulator | `g80-platform` |
| the desktop app | `g80-installer` |
| one app | `g80-app-<id>` |

Never commit: OEM firmware bytes (`.qm`, ELF from the car, images from the rootfs, keys), phone captures, pairing identities, anything from a car excursion, or real signing seeds. CI rejects the known ones; the rule covers the rest.

Contracts: specs live in `g80-platform/specs`; change them there first, with a version bump and vectors. `PLATFORM_REF` pins the `g80-platform` commit this repo is tested against.

Tests before commit: `python3 -m unittest discover -s tests`.

Versions: semver; bump in the same change (rules: `g80-platform/AGENTS.md`).

Commit to main only when the owner asks. Never push unless told.

Cards that need a human at the car follow `g80-platform/docs/guided_cards.md` (the "cards command the owner" rules).
