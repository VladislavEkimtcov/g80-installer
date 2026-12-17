# Windows native installer (C# / WPF, IoT-minimal)

The native Windows port of the G80 Apps installer, built with only what Windows itself ships
(.NET Framework 4.8, the in-box `csc` = C# 5, MSBuild 4 with the WPF targets). No SDK, NuGet, `dotnet`,
or Python. Ships as one self-contained `.exe`.

**Status: step 1 only (crypto).** `src/Crypto/` has Ed25519 verify, BLAKE2b-512, and minisign parse/verify;
`build.cmd` builds and runs the tests with the in-box compiler (15 passing), and CI runs them on
`windows-latest`. The UI, drive/card logic, download, and sources are **not** built yet.

**The remaining work and the hard rules are the handoff spec in [`../docs/native-ports.md`](../docs/native-ports.md).**
This port is for people (owners download it); the Python reference is for agents. Parity with the reference
and the finished macOS port is tracked in [`../PARITY.md`](../PARITY.md) (`python3 tools/parity.py` lists what
Windows owes) and tested through [`../spec/`](../spec/) (texts, cases, byte-exact card vectors).

```cmd
build.cmd            rem build + run the crypto tests (g80-platform next to this repo, or set G80_PLATFORM)
```
