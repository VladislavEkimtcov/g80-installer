// Anonymous, zero-library self-updater for release builds, in the style of SleepPicker's AutoUpdater.
//
// A HEAD request to GitHub's /releases/latest (no redirect followed) answers 302 with Location
// .../releases/tag/vX.Y.Z, so the newest version is read without the rate-limited API. When it is newer:
//   1. the release's fixed-name asset (G80-Apps-macOS.zip) is downloaded beside the app as
//      ".G80 Apps.app.download" in the background,
//   2. unpacked (ditto) and checked: same bundle id, the tag's version, a Mach-O executable, a valid code
//      signature; then staged as ".G80 Apps.app.new",
//   3. the window and the app menu say "Updating on restart (v0.4.0 -> v0.5.0)",
//   4. when the app quits, the running bundle is renamed ".G80 Apps.app.old" and the new one moved into place,
//   5. the next launch deletes ".old".
// Nothing is replaced when the app's folder is not writable without asking for a password (a standard
// user's /Applications, the read-only DMG, App Translocation): updates then stay off, quietly.
// Only release builds start it (ENABLE_AUTO_UPDATE, see AutoUpdate.swift); the logic here is always
// compiled so the tests can drive it.
import Foundation
import Security

struct UpdaterConfig {
    var latestURL: String
    var assetURLFormat: String  // %@ = tag
    var appPath: String
    var bundleId: String
    var currentVersion: String
}

// feature: update.self
final class Updater {
    let config: UpdaterConfig
    private let lock = NSLock()
    private var checking = false
    private var swapped = false
    private(set) var targetTag: String?
    private(set) var statusText: String?
    var onStatusChanged: (() -> Void)?

    init(_ c: UpdaterConfig) {
        config = c
    }

    private var dir: String { return FS.dirname(config.appPath) }
    private var base: String { return FS.basename(config.appPath) }
    var newPath: String { return FS.join(dir, "." + base + ".new") }
    var oldPath: String { return FS.join(dir, "." + base + ".old") }
    var downloadPath: String { return FS.join(dir, "." + base + ".download") }

    var isUpdatePending: Bool {
        lock.lock()
        defer { lock.unlock() }
        return targetTag != nil
    }

    var displayStatus: String {
        lock.lock()
        defer { lock.unlock() }
        return statusText ?? "Up to date (v\(config.currentVersion))"
    }

    // MARK: pure helpers (spec/cases/update.json)

    /// The release tag from a Location header: ".../releases/tag/v1.2.3" -> "1.2.3"; anything else nil.
    static func versionFromLocation(_ loc: String?) -> String? {
        guard var s = loc?.trimmingCharacters(in: .whitespacesAndNewlines), !s.isEmpty else { return nil }
        if let q = s.firstIndex(where: { $0 == "?" || $0 == "#" }) {
            s = String(s[..<q])
        }
        while s.hasSuffix("/") {
            s.removeLast()
        }
        let parts = s.components(separatedBy: "/")
        guard parts.count >= 3, parts[parts.count - 2] == "tag" else { return nil }
        var tag = parts[parts.count - 1]
        if tag.hasPrefix("v") || tag.hasPrefix("V") {
            tag.removeFirst()
        }
        return parseVersion(tag) != nil ? tag : nil
    }

    /// "1.2.3" or "1.2" (missing parts are 0); pre-release or other text is nil.
    static func parseVersion(_ s: String) -> [Int]? {
        let p = s.components(separatedBy: ".")
        guard (2...4).contains(p.count) else { return nil }
        var out: [Int] = []
        for x in p {
            guard !x.isEmpty, x.unicodeScalars.allSatisfy({ $0 >= "0" && $0 <= "9" }), let n = Int(x) else { return nil }
            out.append(n)
        }
        while out.count < 4 { out.append(0) }
        return out
    }

    static func isNewer(_ remote: String, than local: String) -> Bool {
        guard let r = parseVersion(remote), let l = parseVersion(local) else { return false }
        return r.lexicographicallyPrecedes(l) == false && r != l
    }

    // MARK: checks

    /// Can this copy replace itself without a password prompt?
    func canReplaceSelf() -> Bool {
        if config.appPath.contains("/AppTranslocation/") { return false }
        return access(dir, W_OK) == 0 && access(config.appPath, W_OK) == 0
    }

    func start() {
        cleanupOld()
        checkExistingStaged()
    }

    /// One check; downloads and stages when newer. Safe to call from any thread, runs synchronously.
    func checkNow() {
        lock.lock()
        if checking || targetTag != nil {
            lock.unlock()
            return
        }
        checking = true
        lock.unlock()
        defer {
            lock.lock()
            checking = false
            lock.unlock()
        }
        guard canReplaceSelf() else {
            setStatus(nil, "Updates are off for this copy (move G80 Apps to Applications)")
            return
        }
        guard let tag = Updater.versionFromLocation(HTTP.redirectLocation(config.latestURL, timeout: 15)),
              Updater.isNewer(tag, than: config.currentVersion) else {
            return
        }
        if FS.isDir(newPath), validateBundle(newPath, expectVersion: tag) {
            setStatus(tag, pendingText(tag))
            return
        }
        let url = String(format: config.assetURLFormat, "v" + tag)
        let unpack = downloadPath + ".unpack"
        defer {
            try? FS.remove(downloadPath)
            try? FS.remove(unpack)
        }
        do {
            try? FS.remove(downloadPath)
            try HTTP.download(url, to: downloadPath, maxBytes: 200 * 1024 * 1024, timeout: 120)
            try? FS.remove(unpack)
            try FS.mkdirs(unpack)
            guard runDitto(["-x", "-k", downloadPath, unpack]) else { return }
            guard let app = ((try? FS.listdir(unpack)) ?? []).first(where: { !$0.hasPrefix(".") && $0.hasSuffix(".app") }) else { return }
            let staged = FS.join(unpack, app)
            guard validateBundle(staged, expectVersion: tag) else { return }
            try? FS.remove(newPath)
            try FS.rename(staged, newPath)
            setStatus(tag, pendingText(tag))
        } catch {
            // network down or no permission: try again at the next check
        }
    }

    private func pendingText(_ tag: String) -> String {
        return "Updating on restart (v\(config.currentVersion) -> v\(tag))"
    }

    private func setStatus(_ tag: String?, _ text: String?) {
        lock.lock()
        targetTag = tag
        statusText = text
        lock.unlock()
        onStatusChanged?()
    }

    private func runDitto(_ args: [String]) -> Bool {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/ditto")
        p.arguments = args
        do {
            try p.run()
            p.waitUntilExit()
            return p.terminationStatus == 0
        } catch {
            return false
        }
    }

    /// The staged app is ours, is the version the tag names, runs here, and its signature holds.
    func validateBundle(_ path: String, expectVersion: String?) -> Bool {
        guard let b = Bundle(path: path), let info = b.infoDictionary,
              (info["CFBundleIdentifier"] as? String) == config.bundleId,
              let v = info["CFBundleShortVersionString"] as? String else { return false }
        if let e = expectVersion, v != e { return false }
        guard let exe = b.executablePath, FS.size(exe) >= 32768, let h = FileHandle(forReadingAtPath: exe) else { return false }
        let magic = [UInt8](h.readData(ofLength: 4))
        h.closeFile()
        let machO: Set<[UInt8]> = [[0xCA, 0xFE, 0xBA, 0xBE], [0xCF, 0xFA, 0xED, 0xFE], [0xBE, 0xBA, 0xFE, 0xCA]]
        guard machO.contains(magic) else { return false }
        var code: SecStaticCode?
        guard SecStaticCodeCreateWithPath(URL(fileURLWithPath: path) as CFURL, [], &code) == errSecSuccess, let c = code else {
            return false
        }
        return SecStaticCodeCheckValidity(c, SecCSFlags(rawValue: kSecCSCheckAllArchitectures), nil) == errSecSuccess
    }

    private func checkExistingStaged() {
        guard FS.isDir(newPath) else { return }
        if let v = Bundle(path: newPath)?.infoDictionary?["CFBundleShortVersionString"] as? String,
           Updater.isNewer(v, than: config.currentVersion), validateBundle(newPath, expectVersion: v) {
            setStatus(v, pendingText(v))
            return
        }
        try? FS.remove(newPath)
    }

    /// On quit: running bundle -> .old, staged -> the app's place. Silent; never blocks quitting.
    func applyPending() {
        lock.lock()
        if swapped {
            lock.unlock()
            return
        }
        swapped = true
        lock.unlock()
        guard FS.isDir(newPath) else { return }
        // checked again right before the swap: the staged app must still be this app, newer, signed
        guard let v = Bundle(path: newPath)?.infoDictionary?["CFBundleShortVersionString"] as? String,
              Updater.isNewer(v, than: config.currentVersion), validateBundle(newPath, expectVersion: v) else {
            try? FS.remove(newPath)
            return
        }
        try? FS.remove(oldPath)
        do {
            try FS.rename(config.appPath, oldPath)
        } catch {
            return
        }
        do {
            try FS.rename(newPath, config.appPath)
        } catch {
            try? FS.rename(oldPath, config.appPath)
        }
    }

    func cleanupOld() {
        try? FS.remove(oldPath)
        try? FS.remove(downloadPath)
        try? FS.remove(downloadPath + ".unpack")
    }
}
