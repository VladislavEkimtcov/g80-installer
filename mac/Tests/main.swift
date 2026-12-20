// The native port's tests: plain executable, no XCTest (builds with swiftc alone, as the app does).
//   g80mac-tests --repo <g80-installer> [--app <built .app>] [--platform <g80-platform>] [--disk-image] [--live]
// Reads spec/ (texts, cases, vectors exported from the Python reference) so the port stays in lockstep.
import Foundation

final class T {
    var passed = 0
    var failed = 0
    var skipped = 0
    var failures: [String] = []
    private var section = ""

    func section(_ s: String) {
        section = s
        print("\n== \(s)")
    }

    func ok(_ cond: Bool, _ what: String, _ detail: @autoclosure () -> String = "") {
        if cond {
            passed += 1
            print("  PASS \(what)")
        } else {
            failed += 1
            let d = detail()
            print("  FAIL \(what)\(d.isEmpty ? "" : ": \(d)")")
            failures.append("\(section): \(what)")
        }
    }

    func eq<V: Equatable>(_ a: V, _ b: V, _ what: String) {
        ok(a == b, what, "got \(a), expected \(b)")
    }

    func skip(_ what: String) {
        skipped += 1
        print("  SKIP \(what)")
    }

    func throwsError(_ what: String, contains: String? = nil, _ body: () throws -> Void) {
        do {
            try body()
            ok(false, what, "no error")
        } catch {
            if let c = contains {
                ok("\(error)".contains(c), what, "error was: \(error)")
            } else {
                ok(true, what)
            }
        }
    }
}

struct TestEnv {
    let repo: String
    let app: String?
    let platform: String?
    let diskImage: Bool
    let live: Bool
    let tmp: String

    var spec: String { return FS.join(repo, "spec") }

    func scratch(_ name: String) -> String {
        let p = FS.join(tmp, name)
        try? FS.remove(p)
        try? FS.mkdirs(p)
        return p
    }
}

func run(_ exe: String, _ args: [String], env: [String: String]? = nil) -> (Int32, String) {
    let p = Process()
    p.executableURL = URL(fileURLWithPath: exe)
    p.arguments = args
    if let e = env {
        p.environment = ProcessInfo.processInfo.environment.merging(e) { $1 }
    }
    let pipe = Pipe()
    p.standardOutput = pipe
    p.standardError = pipe
    do {
        try p.run()
    } catch {
        return (-1, "\(error)")
    }
    let out = pipe.fileHandleForReading.readDataToEndOfFile()
    p.waitUntilExit()
    return (p.terminationStatus, String(decoding: out, as: UTF8.self))
}

func copyTree(_ src: String, _ dst: String) {
    try? FS.remove(dst)
    if FS.isDir(src) {
        _ = run("/usr/bin/ditto", [src, dst])
    } else {
        try? FS.mkdirs(dst)
    }
}

// MARK: main

var args = CommandLine.arguments
func arg(_ name: String) -> String? {
    guard let i = args.firstIndex(of: name), i + 1 < args.count else { return nil }
    return args[i + 1]
}

// tools/emulator_dryrun.sh --native: the native Flow from welcome to done on a prepared card, the same
// checks as the reference's step 3 (prints PASS/FAIL, exit 1 on any failure)
if args.count >= 5 && args[1] == "flow-dryrun" {
    let (src, drives, cfg) = (args[2], args[3], args[4])
    if let r = arg("--repo") { Texts.overridePath = FS.join(r, "spec", "texts.json") }
    var fails = 0
    func check(_ ok: Bool, _ what: String, _ detail: String = "") {
        print("  \(ok ? "PASS" : "FAIL") \(what)\(ok ? "" : ": \(detail)")")
        if !ok { fails += 1 }
    }
    var ejected: [String] = []
    let flow = Flow(configDir: cfg, listDrives: { Drives.listFake(drives) }, eject: { ejected.append($0) }, overrideSource: src)
    flow.nextFromWelcome(background: false)
    let s = flow.cardSummary()
    check(flow.state == .card && s.title == Texts.t("card_title_map"), "the card is found and called a map card", "\(flow.state) \(s.title) \(flow.errorMessage)")
    let opts = Dictionary(uniqueKeysWithValues: flow.appOptions.map { ($0.id, $0) })
    let want = (arg("--apps") ?? "carplay durak q20 broadsheet").split(separator: " ").map(String.init)
    check(Set(opts.keys).isSuperset(of: want), "the apps are offered (\(want.joined(separator: ", ")))", "\(opts.keys.sorted())")
    check(opts["carplay"]?.allowed == true && opts["carplay"]?.selectedByDefault == true, "CarPlay allowed and ticked by default")
    flow.setSelectedApps(want)
    check(flow.startInstall(background: true), "Install starts")
    flow.waitIdle(timeout: 300)
    check(flow.state == .done, "done screen", "\(flow.state) \(flow.errorTitle) \(flow.errorMessage)")
    check(flow.doneMessage == Texts.t("done_update_needed"), "done: the car needs the update")
    check(ejected.count == 1, "the card was ejected once", "\(ejected)")
    let st = try? Card.state(FS.join(drives, "GENESIS_SD"))
    check(st?.apps == want.sorted(), "the card holds the apps", st?.formatted ?? "no state")
    print("  card: " + (st?.formatted.replacingOccurrences(of: "\n", with: "; ") ?? ""))
    exit(fails == 0 ? 0 : 1)
}

let repo = FS.resolve(arg("--repo") ?? FileManager.default.currentDirectoryPath)
var platform = arg("--platform") ?? ProcessInfo.processInfo.environment["G80_PLATFORM"]
if platform == nil {
    for c in [FS.join(repo, "..", "g80-platform"), FS.join(repo, "g80-platform")] where FS.isDir(FS.join(c, "tests", "vectors")) {
        platform = FS.resolve(c)
        break
    }
}
let tmpRoot = FS.join(NSTemporaryDirectory(), "g80mac-tests-\(getpid())")
try? FS.mkdirs(tmpRoot)
// never the real default source over the network in tests (as the reference's tests)
setenv("G80_DEFAULT_PUBKEY_FILE", FS.join(repo, "tests", "fixtures", "default_placeholder.pub"), 1)
Texts.overridePath = FS.join(repo, "spec", "texts.json")

let env = TestEnv(repo: repo, app: arg("--app"), platform: platform, diskImage: args.contains("--disk-image"),
                  live: args.contains("--live"), tmp: tmpRoot)
let t = T()
coreTests(t, env)
cardVectorTests(t, env)
copyFirstTests(t, env)
flowTests(t, env)
updaterTests(t, env)
driveTests(t, env)
try? FS.remove(tmpRoot)

print("\n\(t.passed) passed, \(t.failed) failed, \(t.skipped) skipped")
for f in t.failures {
    print("  FAILED: \(f)")
}
exit(t.failed == 0 ? 0 : 1)
