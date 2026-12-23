// Card layout, arming and state (spec 70 sections 3-4, spec 90 section 3): g80card/card.py and templates.py.
// Byte parity with the Python reference is checked by spec/vectors/card (see PARITY.md).
import Foundation

struct CardError: Error, CustomStringConvertible {
    let description: String
    init(_ d: String) { description = d }
}

struct CardState {
    var state: String
    var action: String
    var apps: [String]
    var stash: [String]
    var root: [String]
    var g80cpOff: Bool

    /// format_state: spec 90 section 3 "key value" lines.
    var formatted: String {
        return [
            "state \(state)",
            "action \(action)",
            "apps \(apps.isEmpty ? "none" : apps.joined(separator: ","))",
            "stash \(stash.isEmpty ? "none" : stash.joined(separator: ","))",
            "root \(root.isEmpty ? "none" : root.joined(separator: ","))",
            "g80cp_off \(g80cpOff ? "yes" : "no")",
        ].joined(separator: "\n") + "\n"
    }
}

struct ParsedStateFile {
    var state = ""
    var action = ""
    var armed = ""
    var stash: [(String, String)] = []
    var root: [(String, String)] = []
    var armedShell: String?
    var armedLauncher: String?
}

// feature: card.arm, card.stash, card.ver_patch, card.templates
enum Card {
    static let defaultVerName = "2017_G80_9_2_in_touch_USA.ver"
    static let oursMarker = Data("G80 Apps: checked installer".utf8)
    static let g80cpOffText = "Apps off: with this card in, the factory SiriusXM Data app runs (spec 10 section 2)\n"
    static let installerKeepCarry = ["stash", "STATE", "armed"]
    static let installerPayloadItems = ["manifest", "payload", "tree", "launcher.list", "guide", "tools"]

    static func isOurs(_ appUpgradePath: String) -> Bool {
        guard FS.isFile(appUpgradePath), let h = FileHandle(forReadingAtPath: appUpgradePath) else { return false }
        defer { h.closeFile() }
        let head = h.readData(ofLength: 400)
        return head.range(of: oursMarker) != nil
    }

    static func parseStateFile(_ path: String) -> ParsedStateFile {
        var info = ParsedStateFile()
        guard FS.isFile(path), let text = try? FS.readTextReplacing(path) else { return info }
        for raw in pySplitLines(text) {
            let parts = pySplit(raw)
            guard let kw = parts.first else { continue }
            if kw == "state" && parts.count >= 2 && info.state.isEmpty {
                info.state = parts[1]
            } else if kw == "action" && parts.count >= 2 && info.action.isEmpty {
                info.action = parts[1]
            } else if kw == "armed" && parts.count >= 2 {
                if info.armed.isEmpty {
                    info.armed = parts[1...].joined(separator: " ")
                }
                // recognize.py: the last "shell"/"launcher" pair on any armed line wins
                if parts.count >= 3 {
                    for i in 1..<(parts.count - 1) {
                        if parts[i] == "shell" { info.armedShell = parts[i + 1] }
                        if parts[i] == "launcher" { info.armedLauncher = parts[i + 1] }
                    }
                }
            } else if kw == "stash" && parts.count >= 3 {
                info.stash.append((parts[1], parts[2]))
            } else if kw == "root" && parts.count >= 3 {
                info.root.append((parts[1], parts[2]))
            }
        }
        return info
    }

    // MARK: .lge.upgrade.xml and .ver

    static func bumpVerStr(_ v: String) -> String {
        guard let dot = v.lastIndex(of: ".") else { return v }
        let head = v[..<dot]
        let last = String(v[v.index(after: dot)...])
        let n = (Int(last) ?? 0) + 1
        var s = String(n)
        while s.count < last.count {
            s = "0" + s
        }
        return head + "." + s
    }

    /// bump_upgrade_version_text: raise <version> and the matching <versionCountry> by one.
    static func bumpUpgradeVersionText(_ text: String) throws -> (String, String, String) {
        guard let m = regexFirstMatch("<version>([^<]+)</version>", text), let old = m[1],
              regexMatches("\\.[0-9]+$", old) else {
            throw CardError("no usable <version> in .lge.upgrade.xml")
        }
        let new = bumpVerStr(old)
        var out = text
        for tag in ["version", "versionCountry"] {
            out = out.replacingOccurrences(of: "<\(tag)>\(old)</\(tag)>", with: "<\(tag)>\(new)</\(tag)>")
        }
        return (out, old, new)
    }

    /// In place, line endings untouched (the OEM file is CRLF).
    @discardableResult
    static func bumpUpgradeVersionFile(_ path: String) throws -> (String, String) {
        let data = try FS.readData(path)
        guard let text = String(data: data, encoding: .utf8) else {
            throw CardError("\(path) is not UTF-8")
        }
        let (out, old, new) = try bumpUpgradeVersionText(text)
        try FS.writePlain(path, Data(out.utf8), mode: currentMode(path))
        return (old, new)
    }

    private static func currentMode(_ p: String) -> mode_t {
        var st = stat()
        return stat(p, &st) == 0 ? (st.st_mode & 0o7777) : 0o644
    }

    /// (size, unsigned crc32, signed crc32) as tools/update_checksum.py computes them.
    static func computeVerCrcSize(_ path: String) throws -> (Int64, UInt32, Int64) {
        guard FS.isFile(path) else {
            throw CardError("file not found for checksum: \(path)")
        }
        let data = try FS.readData(path)
        let crc = CRC32.checksum(data)
        let signed = crc > 0x7FFF_FFFF ? Int64(crc) - 0x1_0000_0000 : Int64(crc)
        return (Int64(data.count), crc, signed)
    }

    /// Split bytes into lines keeping each terminator (\n, \r\n or a lone \r), as Python's newline="" does.
    static func splitLinesKeepingEnds(_ data: Data) -> [Data] {
        let b = [UInt8](data)
        var lines: [Data] = []
        var start = 0
        var i = 0
        while i < b.count {
            if b[i] == 0x0A {
                lines.append(Data(b[start...i]))
                start = i + 1
            } else if b[i] == 0x0D {
                if i + 1 < b.count && b[i + 1] == 0x0A {
                    i += 1
                }
                lines.append(Data(b[start...i]))
                start = i + 1
            }
            i += 1
        }
        if start < b.count {
            lines.append(Data(b[start...]))
        }
        return lines
    }

    /// patch_ver_file: set CRC32 and size of target in a .ver, every other byte and line ending kept.
    static func patchVerFile(_ verPath: String, target: String, replacement: String) throws {
        guard FS.isFile(verPath) else {
            throw CardError(".ver file not found: \(verPath)")
        }
        let (size, _, signed) = try computeVerCrcSize(replacement)
        var out = Data()
        var patched = false
        for line in splitLinesKeepingEnds(try FS.readData(verPath)) {
            var bodyEnd = line.count
            let lb = [UInt8](line)
            while bodyEnd > 0 && (lb[bodyEnd - 1] == 0x0A || lb[bodyEnd - 1] == 0x0D) {
                bodyEnd -= 1
            }
            let body = Array(lb[0..<bodyEnd])
            var parts = body.split(separator: 0x7C, omittingEmptySubsequences: false).map { Array($0) }
            if parts.count >= 5, String(decoding: parts[1], as: UTF8.self).hasSuffix(target) {
                parts[3] = Array(String(signed).utf8)
                parts[4] = Array(String(size).utf8)
                out += Data(parts.joined(separator: [0x7C]))
                out += Data(lb[bodyEnd...])
                patched = true
            } else {
                out += line
            }
        }
        if !patched {
            throw CardError("could not find entry for '\(target)' in \(verPath)")
        }
        try FS.writePlain(verPath, out, mode: currentMode(verPath))
    }

    // MARK: state

    static func rootVerFiles(_ root: String) -> [String] {
        let names = (try? FS.listdir(root)) ?? []
        return sortedByCodePoint(names.filter { !$0.hasPrefix(".") && $0.hasSuffix(".ver") && FS.isFile(FS.join(root, $0)) })
    }

    static func rootInstallFiles(_ root: String) -> [String] {
        var names: [String] = []
        for c in ["AppUpgrade", ".lge.upgrade.xml"] where FS.isFile(FS.join(root, c)) {
            names.append(c)
        }
        names += rootVerFiles(root)
        return sortedByCodePoint(names)
    }

    static func state(_ root: String) throws -> CardState {
        guard FS.isDir(root) else {
            throw CardError("no folder \(root)")
        }
        let g = FS.join(root, "g80apps")
        let i = FS.join(g, ".installer")
        let parsed = parseStateFile(FS.join(i, "STATE"))
        var apps: [String] = []
        if FS.isDir(g) {
            apps = sortedByCodePoint(((try? FS.listdir(g)) ?? []).filter { !$0.hasPrefix(".") && FS.isDir(FS.join(g, $0)) })
        }
        var stash: [String] = []
        let sd = FS.join(i, "stash")
        if FS.isDir(sd) {
            stash = sortedByCodePoint(((try? FS.listdir(sd)) ?? []).filter { !$0.hasPrefix("._") && FS.isFile(FS.join(sd, $0)) })
        }
        return CardState(state: parsed.state.isEmpty ? "none" : parsed.state,
                         action: parsed.action.isEmpty ? "none" : parsed.action,
                         apps: apps, stash: stash, root: rootInstallFiles(root),
                         g80cpOff: FS.lexists(FS.join(root, "g80cp_off")))
    }

    // MARK: templates (T1.3)

    static func supportedFromCore(_ corePkg: String) throws -> (String, String) {
        let zip = try ZipReader(path: corePkg)
        var text = ""
        for a in ["install", "restore", "stock"] {
            let n = "payload/installer/manifest.\(a)"
            if zip.entry(n) != nil {
                text += String(decoding: try zip.read(n), as: UTF8.self) + "\n"
            }
        }
        for line in pySplitLines(text) {
            let p = pySplit(line)
            if p.count >= 3 && p[0] == "SUPPORTED" {
                if !regexMatches("^[0-9]{4}-[0-9]{2}-[0-9]{2}$", p[2]) || !regexMatches("\\.[0-9]+$", p[1]) {
                    throw CardError("unusable SUPPORTED line: '\(line)'")
                }
                return (p[1], p[2])
            }
        }
        throw CardError("the core package's manifest has no SUPPORTED line")
    }

    static func templateXml(_ version: String, _ buildDate: String) -> Data {
        let lines = [
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
            "<dhavn>",
            "\t<upgrade-mode>user</upgrade-mode>",
            "\t<build-date>\(buildDate)</build-date>",
            "\t<version>\(version)</version>",
            "\t<versionCountry>\(version)</versionCountry>",
            "</dhavn>",
        ]
        return Data((lines.joined(separator: "\r\n") + "\r\n").utf8)
    }

    static func templateVer() -> Data {
        let dir = "2017_G80_9_2_in_touch_USA"
        let lines = [
            "+|2|G80APPS.TEMPLATE|GN|\(dir)|2|0",
            "\(dir)|.lge.upgrade.xml|1|0|0|1",
            "\(dir)|AppUpgrade|2|0|0|1",
        ]
        return Data((lines.joined(separator: "\n") + "\n").utf8)
    }

    static func writeTemplates(_ corePkg: String, _ outDir: String) throws -> String {
        let (v, d) = try supportedFromCore(corePkg)
        try FS.mkdirs(outDir)
        try FS.writePlain(FS.join(outDir, ".lge.upgrade.xml"), templateXml(v, d))
        try FS.writePlain(FS.join(outDir, defaultVerName), templateVer())
        return outDir
    }

    // MARK: install

    static func copyFilePlain(_ src: String, _ dst: String, mode: mode_t? = nil) throws {
        let m = mode ?? (FS.isExecutableNoFollow(src) ? 0o755 : 0o644)
        try FS.writePlain(dst, try FS.readData(src), mode: m)
    }

    static func copyTreePlain(_ src: String, _ dst: String) throws {
        if FS.isRegularNoFollow(src) {
            try copyFilePlain(src, dst)
            return
        }
        var st = stat()
        if lstat(src, &st) == 0 && (st.st_mode & S_IFMT) == S_IFDIR {
            try FS.mkdirs(dst)
            for name in sortedByCodePoint(try FS.listdir(src)) where !name.hasPrefix("._") {
                try copyTreePlain(FS.join(src, name), FS.join(dst, name))
            }
        }
    }

    static func checkRefusedRoot(_ root: String) throws {
        let home = NSHomeDirectory()
        let bad: Set<String> = ["/", home, FS.resolve(home)]
        for p in [FS.abspath(root), FS.resolve(root)] where bad.contains(p) {
            throw CardError("refusing card root \(root)")
        }
    }

    static func extractAppPkg(_ pkg: String, _ dest: String) throws {
        try FS.mkdirs(dest)
        let zip = try ZipReader(path: pkg)
        for info in zip.entries where info.filename.hasPrefix("payload/") {
            let rel = String(info.filename.dropFirst("payload/".count))
            let mode: mode_t = (info.unixMode & 0o111) != 0 ? 0o755 : 0o644
            try FS.writePlain(FS.join(dest, rel), try zip.read(info), mode: mode)
        }
    }

    static func extractCoreInstaller(_ corePkg: String, action: String, dest: String) throws -> Data {
        let manifestEntry = "payload/installer/manifest.\(action)"
        var appUpgrade: Data?
        var manifestFound = false
        try FS.mkdirs(dest)
        let zip = try ZipReader(path: corePkg)
        for info in zip.entries {
            let name = info.filename
            if name == "payload/AppUpgrade" {
                appUpgrade = try zip.read(info)
                continue
            }
            if !name.hasPrefix("payload/installer/") { continue }
            let rel = String(name.dropFirst("payload/installer/".count))
            let mode: mode_t = (info.unixMode & 0o111) != 0 ? 0o755 : 0o644
            if name == manifestEntry {
                try FS.writePlain(FS.join(dest, "manifest"), try zip.read(info), mode: 0o644)
                manifestFound = true
            } else if rel.hasPrefix("manifest.") {
                continue
            } else if rel.hasPrefix("guide/") || rel.hasPrefix("tools/") {
                try FS.writePlain(FS.join(dest, rel), try zip.read(info), mode: mode)
            } else if rel.hasPrefix("payload/") {
                if action != "stock" {
                    try FS.writePlain(FS.join(dest, rel), try zip.read(info), mode: mode)
                }
            } else if rel.hasPrefix("tree/") || rel == "launcher.list" {
                if action == "install" {
                    try FS.writePlain(FS.join(dest, rel), try zip.read(info), mode: mode)
                }
            }
        }
        guard let au = appUpgrade else {
            throw CardError("core package missing payload/AppUpgrade: \(corePkg)")
        }
        if !manifestFound {
            throw CardError("core package missing \(manifestEntry): \(corePkg)")
        }
        return au
    }

    /// Every file below top: path (with "/") to SHA-256, read from the card.
    static func treeHashes(_ top: String) throws -> [String: String] {
        var out: [String: String] = [:]
        try FS.walk(top) { dir, dirs, files in
            for f in files {
                let p = FS.join(dir, f)
                out[String(p.dropFirst(top.count + 1))] = try Hash.sha256File(p)
            }
            return dirs
        }
        return out
    }

    /// nil when both trees hold the same files with the same bytes, else the first difference.
    static func treeDiff(_ got: [String: String], _ want: [String: String]) -> String? {
        for (k, v) in want {
            guard let h = got[k] else { return "\(k) missing" }
            if h != v { return "\(k) differs" }
        }
        for k in got.keys where want[k] == nil {
            return "\(k) not written"
        }
        return nil
    }

    static func stamp(_ date: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.timeZone = TimeZone.current
        f.dateFormat = "yyyy-MM-dd'T'HH:mm:ss"
        return f.string(from: date)
    }

    /// install_card: stage app/core packages onto a card and optionally arm it. `stampOverride` fixes the
    /// STATE time for the parity vectors; `say` receives the lines the Python CLI prints.
    @discardableResult
    static func install(_ cardRoot: String, corePkg: String? = nil, arm: String? = nil, updateDir: String? = nil,
                        appPkgs: [String] = [], stampOverride: String? = nil,
                        say: (String) -> Void = { _ in }) throws -> CardState {
        if let a = arm, !["install", "restore", "stock"].contains(a) {
            throw CardError("--arm takes install, restore or stock (got '\(a)')")
        }
        if arm != nil && corePkg == nil {
            throw CardError("--arm requires --core <core.g80pkg>")
        }
        guard FS.isDir(cardRoot) else {
            throw CardError("no folder \(cardRoot)")
        }
        let root = FS.abspath(cardRoot)
        try checkRefusedRoot(root)
        if FS.lexists(FS.join(root, "AppUpgrade.oem")) || FS.lexists(FS.join(root, "g80mod", "oem_stock")) {
            throw CardError("\(root) is a magic card (AppUpgrade.oem / g80mod/oem_stock): one card, one job")
        }

        // Validate every package before anything on the card changes (spec 90 section 1).
        var coreMeta: Meta?
        if let cp = corePkg {
            do {
                coreMeta = try Package.read(cp)
            } catch {
                throw CardError("invalid core package \(cp): \(error)")
            }
            if (coreMeta!["type"] as? String) != "system" || (coreMeta!["id"] as? String) != "g80.core" {
                throw CardError("\(cp) is not a g80.core system package")
            }
            if let a = arm {
                for key in ["shell", "launcher"] {
                    guard let s = coreMeta![key] as? String, !s.isEmpty else {
                        throw CardError("core package missing '\(key)' version in package.json")
                    }
                }
                let files = coreMeta!["files"] as? [String: Any] ?? [:]
                if files["payload/AppUpgrade"] == nil || files["payload/installer/manifest.\(a)"] == nil {
                    throw CardError("core package missing AppUpgrade or manifest.\(a)")
                }
            }
        }
        var validated: [(String, Meta)] = []
        var seen = Set<String>()
        for ap in appPkgs {
            let m: Meta
            do {
                m = try Package.read(ap)
            } catch {
                throw CardError("invalid app package \(ap): \(error)")
            }
            if (m["type"] as? String) != "app" {
                throw CardError("\(ap) is not an app package (type='\(m["type"] ?? "")')")
            }
            let aid = m["id"] as! String
            if seen.contains(aid) {
                throw CardError("duplicate app id '\(aid)' in arguments")
            }
            seen.insert(aid)
            if let cm = coreMeta, let req = m["requires"] as? [String: Any], let rc = req["core"] as? String {
                let reqV = try Semver.parse(String(rc.dropFirst(2)))
                let coreV = try Semver.parse(cm["version"] as! String)
                if coreV < reqV {
                    throw CardError("app \(aid) requires core >=\(rc.dropFirst(2)), got \(cm["version"]!)")
                }
            }
            validated.append((ap, m))
        }

        // 0. the card as it is
        let g = FS.join(root, "g80apps")
        let i = FS.join(g, ".installer")
        let statePath = FS.join(i, "STATE")
        // feature: card.copy_first
        // A run cut off between the two renames of the g80apps/ swap leaves g80apps.old as the only copy of the
        // apps (and of the STATE that knows where the card's own files are): put it back, never delete it.
        let gOld0 = FS.join(root, "g80apps.old")
        if !FS.exists(g) && FS.isDir(gOld0) {
            try FS.rename(gOld0, g)
            say("g80apps/ put back from g80apps.old (an earlier run stopped half way)")
        }
        let parsed = parseStateFile(statePath)
        let cardSt = parsed.state
        say("card \(root): \(cardSt.isEmpty ? "not armed" : cardSt)")

        if arm != nil && (cardSt.isEmpty || cardSt == "disarmed") && isOurs(FS.join(root, "AppUpgrade")) {
            throw CardError("the root AppUpgrade is our installer but the card has no armed STATE: it would be stashed as the card's own file. Put the card's factory AppUpgrade, .lge.upgrade.xml and .ver back first.")
        }
        let rootVers = rootVerFiles(root)
        if arm != nil && rootVers.count > 1 {
            throw CardError("more than one .ver at the card root")
        }

        // Root files for a card with nothing to stash: our own templates from the core's SUPPORTED line,
        // or an explicit update folder (the frozen builder's way).
        var resolvedUpdateDir = updateDir ?? ""
        var templateTmp: String?
        defer {
            if let t = templateTmp { try? FS.remove(t) }
        }
        if arm != nil {
            var willHaveXml: Bool
            var willHaveVer: Bool
            if cardSt.isEmpty || cardSt == "disarmed" {
                // feature: card.copy_first
                // an old stash is deleted on a first arm only when every file in it is also at the card root,
                // byte for byte (the car put them back when it disarmed); otherwise it may be the only copy of the
                // card's own files: refused before anything changes
                let oldStash = FS.join(i, "stash")
                if FS.isDir(oldStash) {
                    for f in sortedByCodePoint(try FS.listdir(oldStash)) where !f.hasPrefix("._") && FS.isFile(FS.join(oldStash, f)) {
                        let rf = FS.join(root, f)
                        if !FS.isFile(rf) {
                            throw CardError("stash/\(f) is not at the card root: the card's own \(f) would be lost; restore it from the OEM card backup")
                        }
                        if try Hash.sha256File(rf) != Hash.sha256File(FS.join(oldStash, f)) {
                            throw CardError("stash/\(f) is not at the card root: the card's own \(f) would be lost; restore it from the OEM card backup")
                        }
                    }
                }
                willHaveXml = FS.isFile(FS.join(root, ".lge.upgrade.xml"))
                willHaveVer = rootVers.count == 1
            } else {
                let sd = FS.join(i, "stash")
                for (fn, expected) in parsed.stash {
                    let sp = FS.join(sd, fn)
                    let rp = FS.join(root, fn)
                    var actual = ""
                    if FS.isFile(sp) {
                        actual = try Hash.sha256File(sp)
                    } else if FS.isFile(rp), try Hash.sha256File(rp) == expected {
                        actual = expected
                    }
                    if actual != expected {
                        throw CardError("stash/\(fn) does not match STATE: the card's own \(fn) is lost; restore it from the OEM card backup")
                    }
                }
                let names = parsed.stash.map { $0.0 }
                willHaveXml = names.contains(".lge.upgrade.xml")
                willHaveVer = names.contains { $0.hasSuffix(".ver") }
            }
            if (!willHaveXml || !willHaveVer) && updateDir == nil {
                let t = FS.join(NSTemporaryDirectory(), "g80card_tpl.\(UUID().uuidString)")
                templateTmp = t
                do {
                    resolvedUpdateDir = try writeTemplates(corePkg!, t)
                } catch {
                    throw CardError("no root-file templates from the core package: \(error)")
                }
            }
            if !willHaveXml && !FS.isFile(FS.join(resolvedUpdateDir, ".lge.upgrade.xml")) {
                throw CardError("missing \(FS.join(resolvedUpdateDir, ".lge.upgrade.xml"))")
            }
            if !willHaveVer && !FS.isFile(FS.join(resolvedUpdateDir, defaultVerName)) {
                throw CardError("missing \(FS.join(resolvedUpdateDir, defaultVerName))")
            }
        }

        // 4. g80apps/ swap
        let docs = FS.join(root, "Documents")
        if !FS.isDir(docs) {
            try FS.mkdirs(docs)
        }
        let gNew = FS.join(root, "g80apps.new")
        let gOld = FS.join(root, "g80apps.old")
        if FS.exists(gNew) { try FS.remove(gNew) }  // a half-built copy from a run that stopped: g80apps/ is whole
        if FS.exists(gOld) && FS.isDir(g) { try FS.remove(gOld) }  // the swap finished: g80apps/ is the newer one
        try FS.mkdirs(gNew)
        var appIds: [String] = []
        for (ap, m) in validated {
            let aid = m["id"] as! String
            try extractAppPkg(ap, FS.join(gNew, aid))
            appIds.append(aid)
        }
        let iNew = FS.join(gNew, ".installer")
        try FS.mkdirs(iNew)
        for keep in installerKeepCarry where FS.exists(FS.join(i, keep)) {
            try copyTreePlain(FS.join(i, keep), FS.join(iNew, keep))
        }
        var appUpgradeBytes: Data?
        if let a = arm {
            appUpgradeBytes = try extractCoreInstaller(corePkg!, action: a, dest: iNew)
        } else if FS.isDir(i) {
            for item in installerPayloadItems where FS.exists(FS.join(i, item)) {
                try copyTreePlain(FS.join(i, item), FS.join(iNew, item))
            }
        }
        FS.syncVolume(root)
        // copy first: the new folder is complete and read back (every file) before it takes the place of the old
        // one, and the old one is deleted only when the folder now in place is that new one, file for file;
        // otherwise the old one goes back
        let built = try treeHashes(gNew)
        if FS.exists(g) {
            try FS.rename(g, gOld)
        }
        try FS.rename(gNew, g)
        if let diff = treeDiff(try treeHashes(g), built) {
            if FS.isDir(gOld) {
                try FS.rename(g, gNew)
                try FS.rename(gOld, g)
            }
            throw ReadBackError(path: g, what: "is not what was written (\(diff)); the earlier g80apps/ is back")
        }
        if FS.exists(gOld) {
            try FS.remove(gOld)
        }
        FS.syncVolume(root)
        say("g80apps/ on the card:" + (appIds.isEmpty ? " (no apps)" : " " + appIds.joined(separator: " ")))

        // 5. arm
        if let a = arm, let cm = coreMeta, let au = appUpgradeBytes {
            let sd = FS.join(i, "stash")
            let armedDir = FS.join(i, "armed")
            try FS.mkdirs(sd)
            var records: [(String, String)] = []
            if cardSt.isEmpty || cardSt == "disarmed" {
                if FS.exists(sd) { try FS.remove(sd) }
                if FS.exists(armedDir) { try FS.remove(armedDir) }
                try FS.mkdirs(sd)
                for fname in ["AppUpgrade", ".lge.upgrade.xml"] + rootVerFiles(root) {
                    let src = FS.join(root, fname)
                    if !FS.isFile(src) { continue }
                    let dst = FS.join(sd, fname)
                    let before = try Hash.sha256File(src)
                    try FS.moveVerified(src, dst)
                    let after = try Hash.sha256File(dst)
                    if after != before {
                        throw ReadBackError(path: dst, what: "is not the card's own \(fname)")
                    }
                    records.append((fname, after))
                }
                FS.syncVolume(root)
                say("first arm: stashed " + records.map { $0.0 }.joined(separator: " "))
            } else {
                for (fname, expected) in parsed.stash {
                    let sp = FS.join(sd, fname)
                    let rp = FS.join(root, fname)
                    if !FS.isFile(sp) && FS.isFile(rp), try Hash.sha256File(rp) == expected {
                        try FS.moveVerified(rp, sp)
                        say("re-arm: \(fname) back into the stash")
                    }
                    if try !FS.isFile(sp) || Hash.sha256File(sp) != expected {
                        throw CardError("stash/\(fname) does not match STATE: the card's own \(fname) is lost; restore it from the OEM card backup")
                    }
                    records.append((fname, expected))
                }
                say("re-arm: stash kept")
            }
            let sv = records.first { $0.0.hasSuffix(".ver") }?.0 ?? defaultVerName
            let stashedXml = FS.join(sd, ".lge.upgrade.xml")
            if FS.isFile(stashedXml) {
                try copyFilePlain(stashedXml, FS.join(root, ".lge.upgrade.xml"), mode: 0o644)
            } else {
                try copyFilePlain(FS.join(resolvedUpdateDir, ".lge.upgrade.xml"), FS.join(root, ".lge.upgrade.xml"), mode: 0o644)
            }
            let stashedVer = FS.join(sd, sv)
            if FS.isFile(stashedVer) {
                try copyFilePlain(stashedVer, FS.join(root, sv), mode: 0o644)
            } else {
                try copyFilePlain(FS.join(resolvedUpdateDir, defaultVerName), FS.join(root, sv), mode: 0o644)
            }
            let (_, newV) = try bumpUpgradeVersionFile(FS.join(root, ".lge.upgrade.xml"))
            try FS.writePlain(FS.join(root, "AppUpgrade"), au, mode: 0o755)
            try patchVerFile(FS.join(root, sv), target: "AppUpgrade", replacement: FS.join(root, "AppUpgrade"))
            try patchVerFile(FS.join(root, sv), target: ".lge.upgrade.xml", replacement: FS.join(root, ".lge.upgrade.xml"))

            var lines = [
                "state armed",
                "action \(a)",
                "armed \(stampOverride ?? stamp(Date())) shell \(cm["shell"] as! String) launcher \(cm["launcher"] as! String)",
            ]
            for (fname, digest) in records {
                lines.append("stash \(fname) \(digest)")
            }
            for fname in ["AppUpgrade", ".lge.upgrade.xml", sv] {
                lines.append("root \(fname) \(try Hash.sha256File(FS.join(root, fname)))")
            }
            let tmp = FS.join(i, "STATE.tmp")
            try FS.writePlain(tmp, Data((lines.joined(separator: "\n") + "\n").utf8), mode: 0o644)
            try FS.rename(tmp, statePath)
            if a == "stock" {
                try FS.writePlain(FS.join(root, "g80cp_off"), Data(g80cpOffText.utf8), mode: 0o644)
            }
            FS.syncVolume(root)
            say("armed for \(a): Update offers \(newV)")
        }
        if let a = arm, a == "install" || a == "restore", FS.lexists(FS.join(root, "g80cp_off")) {
            unlink(FS.join(root, "g80cp_off"))
            say("removed g80cp_off (Apps no longer forced off by this card)")
        }
        FS.syncVolume(root)
        return try state(root)
    }
}
