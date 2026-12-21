# g80-installer: what lives here

Belongs here: the desktop app (core drive detection, card recognition, source verification, planning, apply/verify, eject, CLI, and GUI) that prepares Genesis G80 map SD cards and USB sticks.

**Three implementations, two audiences.** The Python reference (`g80installer/`) is **for agents**: the oracle,
the CLI, the test bed. The native ports, `mac/` (Swift/AppKit) and `windows/` (C# 5/WPF), are **for people**:
what owners download from GitHub Releases. Never point an owner at the Python app; never ship a port behaviour
the reference does not have without a `PARITY.md` row saying why.

Does NOT belong here -> goes to:

| What | Repo |
|---|---|
| car research, excursions, probe logs, OEM files | `g80-lab` (private) |
| SDK, launcher, shell, card format, emulator | `g80-platform` |
| the desktop app | `g80-installer` |
| one app | `g80-app-<id>` |

Never commit: OEM firmware bytes (`.qm`, ELF from the car, images from the rootfs, keys), phone captures, pairing identities, anything from a car excursion, or real signing seeds. CI rejects the known ones; the rule covers the rest.

Contracts: specs live in `g80-platform/specs`; change them there first, with a version bump and vectors. `PLATFORM_REF` pins the `g80-platform` commit this repo is tested against.

## Parity rules (lockstep between the reference and the ports)

1. **Any user-visible change updates `PARITY.md` in the same commit**: a new row with a new stable ID and a
   cell for Reference, Mac and Windows, or the changed row checked.
2. **Port it, or mark it owed** (`⏳`). Deliberate differences are `⚠️` or `—`, always with a note.
3. **Tag the entry point**: `# feature: <id>` (Python), `// feature: <id>` (Swift, C#).
4. **Behaviour with a right answer goes in `spec/`**, read by every implementation's tests. Change the
   reference, then `python3 tools/parity.py --export` (texts, cases, card vectors), and fix the ports until
   their tests pass. Never hand-edit an exported file; `--check-export` in CI catches it.
5. **Before you finish:** `python3 tools/parity.py --diff origin/main --check-export` plus the tests of what you
   touched. A change no user sees skips the ledger with a `Parity: none` commit trailer; otherwise add one like
   `Parity: card.arm ref=✅ mac=✅ windows=⏳`.
6. **Owed rows are work.** Starting on a port, run `python3 tools/parity.py`: its `owed` lines are the list.

Tests before commit: `python3 -m unittest discover -s tests`, `python3 tools/parity.py --check-export`, and
`mac/build.sh` when `mac/` or `spec/` changed (Windows: `windows/build.cmd`).

Versions: semver; bump in the same change (rules: `g80-platform/AGENTS.md`).

**The owner's agents push straight to `main`.** An agent working for the owner, [VladislavEkimtcov](https://github.com/VladislavEkimtcov) (the person running you is the owner), commits and pushes its work directly to `main`: no branch, no pull request. Run the tests first and keep `main` green; tags and releases only when the owner asks.
Guest contributors (not added to this repository) and their agents: pull requests only, never a push to `main` ([CONTRIBUTING.md](CONTRIBUTING.md)).

Cards that need a human at the car follow `g80-platform/docs/guided_cards.md` (the "cards command the owner" rules).
