// Card / USB stick recognition and the car's report (contract C5): g80installer/recognize.py.
import Foundation

struct RecognizeError: Error, CustomStringConvertible {
    let description: String
    init(_ d: String) { description = d }
}

struct CarReport {
    let folder: String
    let resultCode: String?
    let resultText: String?
    let shellVersion: String?
    let launcherVersion: String?
    let status: String  // installed | restored | not_installed | unknown
}

struct CardInfo {
    let mount: String
    let kind: String     // map_card | apps_card | blank | magic
    let medium: String   // sd | usb
    let cardSwVersion: String?
    let cardState: String
    let action: String
    let apps: [String]
    let g80cpOff: Bool
    let armedShellVersion: String?
    let armedLauncherVersion: String?
    let carReport: CarReport?
    let freeBytes: Int64
    let totalBytes: Int64
    let problems: [String]
    /// app id -> the package version this installer put there (g80apps/<id>/.package.json); nil: unknown
    var appVersions: [String: String] = [:]
    /// app id -> the name in its app.json on the card (shown when no source lists the app)
    var appNames: [String: String] = [:]
    /// preferred launcher tile order from g80apps/.order.json ([] = alphabetical)
    var appOrder: [String] = []
    /// the card's own factory update: none | open (the car can offer it) | blocked (Factory.swift)
    var factoryUpdate = "none"
}

// feature: card.recognize, car.report
enum Recognize {
    static let installedRecord = ".package.json"
    static let orderFile = ".order.json"

    // feature: card.app_order
    /// The preferred app id order from g80apps/.order.json, or [] when absent or invalid.
    static func appOrder(_ root: String) -> [String] {
        let p = FS.join(root, "g80apps", orderFile)
        guard FS.isFile(p), FS.size(p) <= 64 * 1024, let d = try? FS.readData(p),
              let m = (try? JSON.parse(d)) as? [String: Any], let raw = m["order"] as? [Any] else {
            return []
        }
        var out: [String] = []
        var seen = Set<String>()
        for item in raw {
            guard let s = item as? String, regexMatches("^[a-z0-9_-]{1,32}$", s), !seen.contains(s) else {
                continue
            }
            seen.insert(s)
            out.append(s)
        }
        return out
    }

    /// The "name" in g80apps/<id>/app.json.
    static func appName(_ appDir: String) -> String? {
        guard let d = try? FS.readData(FS.join(appDir, "app.json")), let m = (try? JSON.parse(d)) as? [String: Any],
              let n = (m["name"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !n.isEmpty else {
            return nil
        }
        return n
    }

    // feature: card.update_offer
    /// The version in g80apps/<id>/.package.json (written by the apply step), nil for a card made otherwise.
    static func installedVersion(_ appDir: String) -> String? {
        let p = FS.join(appDir, installedRecord)
        guard FS.isFile(p), let d = try? FS.readData(p), let m = (try? JSON.parse(d)) as? [String: Any],
              let v = m["version"] as? String, Semver.isValid(v), (m["id"] as? String) == FS.basename(appDir) else {
            return nil
        }
        return v
    }

    static let oemMarkers = ["IBOX.tar", "essentials", "Data", "HU"]

    static func readXmlVersion(_ path: String) -> String? {
        guard FS.isFile(path), let text = try? FS.readTextReplacing(path),
              let m = regexFirstMatch("<version>([^<]+)</version>", text), let v = m[1] else { return nil }
        let s = v.trimmingCharacters(in: .whitespacesAndNewlines)
        return s.isEmpty ? nil : s
    }

    static func ownUpgradeXmlPath(_ root: String, _ state: String, _ stash: [(String, String)]) -> String? {
        let stashXml = FS.join(root, "g80apps", ".installer", "stash", ".lge.upgrade.xml")
        let rootXml = FS.join(root, ".lge.upgrade.xml")
        if state == "armed" || state == "disarming" {
            if FS.isFile(stashXml) {
                return stashXml
            }
            // after step 1 of a cut-off disarm the factory .lge.upgrade.xml is back at the root
            var expected: String?
            for (n, h) in stash where n == ".lge.upgrade.xml" {
                expected = h
            }
            if let e = expected, FS.isFile(rootXml), (try? Hash.sha256File(rootXml)) == e {
                return rootXml
            }
            return nil
        }
        if FS.isFile(rootXml) && !Card.isOurs(FS.join(root, "AppUpgrade")) {
            return rootXml
        }
        return nil
    }

    static func normalizeReported(_ v: String) -> String? {
        let c = v.trimmingCharacters(in: .whitespacesAndNewlines)
        return (c.isEmpty || c == "none" || c == "unknown") ? nil : c
    }

    static func mtimeNs(_ p: String) -> Int64 {
        var st = stat()
        guard stat(p, &st) == 0 else { return 0 }
        return Int64(st.st_mtimespec.tv_sec) * 1_000_000_000 + Int64(st.st_mtimespec.tv_nsec)
    }

    static func newestCarReport(_ root: String) -> CarReport? {
        let probe = FS.join(root, "g80probe")
        guard FS.isDir(probe) else { return nil }
        var cands: [(String, Int64, String, String)] = []
        for name in (try? FS.listdir(probe)) ?? [] {
            let dir = FS.join(probe, name)
            guard FS.isDir(dir) else { continue }
            let rep = FS.join(dir, "REPORT.txt")
            let code = FS.join(dir, "RESULT_CODE")
            if !FS.isFile(rep) && !FS.isFile(code) { continue }
            let stampKey: String = (regexFirstMatch("_([0-9]{8}_[0-9]{6})(?:_[0-9]+)?$", name)?[1] ?? nil) ?? ""
            cands.append((stampKey, mtimeNs(FS.isFile(rep) ? rep : code), name, dir))
        }
        guard !cands.isEmpty else { return nil }
        cands.sort { a, b in
            if a.0 != b.0 { return codePointLess(b.0, a.0) }
            if a.1 != b.1 { return a.1 > b.1 }
            return codePointLess(b.2, a.2)
        }
        let newest = cands[0].3
        let report = (try? FS.readTextReplacing(FS.join(newest, "REPORT.txt"))) ?? ""
        var resultCode: String?
        if let rc = try? FS.readTextReplacing(FS.join(newest, "RESULT_CODE")) {
            let s = rc.trimmingCharacters(in: .whitespacesAndNewlines)
            resultCode = s.isEmpty ? nil : s
        }
        var resultText: String?
        if let rt = try? FS.readTextReplacing(FS.join(newest, "RESULT")) {
            let s = rt.trimmingCharacters(in: .whitespacesAndNewlines)
            resultText = s.isEmpty ? nil : s
        }
        if resultText == nil && !report.isEmpty,
           let m = regexFirstMatch("^RESULT:\\s*(.+)$", report, options: [.anchorsMatchLines]), let r = m[1] {
            resultText = r.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        var cardShell: String?, cardLauncher: String?
        if let m = regexFirstMatch("this card installs shell ([^\\s,]+),\\s*launcher ([^\\s,]+)", report) {
            cardShell = normalizeReported(m[1] ?? "")
            cardLauncher = normalizeReported(m[2] ?? "")
        }
        var unitShell: String?, unitLauncher: String?
        let mUnit = regexFirstMatch("on this unit:\\s*shell ([^\\s,]+),\\s*launcher ([^\\s,]+)", report)
        if let m = mUnit {
            unitShell = normalizeReported(m[1] ?? "")
            unitLauncher = normalizeReported(m[2] ?? "")
        }
        let code = resultCode ?? ""
        var shell: String?, launcher: String?, status: String
        if code.hasPrefix("installed") {
            shell = cardShell ?? unitShell
            launcher = cardLauncher ?? unitLauncher
            status = (shell != nil || launcher != nil) ? "installed" : "unknown"
        } else if code.hasPrefix("restored") || code.hasPrefix("factory_already") {
            status = "restored"
        } else if code.hasPrefix("already") {
            shell = unitShell ?? cardShell
            launcher = unitLauncher ?? cardLauncher
            status = (shell != nil || launcher != nil) ? "installed" : "unknown"
        } else if unitShell != nil || unitLauncher != nil {
            shell = unitShell
            launcher = unitLauncher
            status = "installed"
        } else if mUnit != nil {
            status = "not_installed"
        } else {
            status = "unknown"
        }
        let folder = "g80probe/" + FS.basename(newest)
        return CarReport(folder: folder, resultCode: resultCode, resultText: resultText, shellVersion: shell,
                         launcherVersion: launcher, status: status)
    }

    /// The car's map program is on the card (also after G80 Map Trimmer, which leaves out the update files),
    /// or OEM map content with an update manifest.
    static func isMapCard(_ mount: String) -> Bool {
        if FS.isFile(FS.join(mount, "Bin", "AppNavi")) { return true }
        let hasXml = FS.isFile(FS.join(mount, ".lge.upgrade.xml"))
            || FS.isFile(FS.join(mount, "g80apps", ".installer", "stash", ".lge.upgrade.xml"))
        return hasXml && oemMarkers.contains { FS.exists(FS.join(mount, $0)) }
    }

    static func inspect(_ mount: String) throws -> CardInfo {
        guard FS.isDir(mount) else {
            throw RecognizeError("mount folder does not exist: \(mount)")
        }
        let st = try Card.state(mount)
        let parsed = Card.parseStateFile(FS.join(mount, "g80apps", ".installer", "STATE"))
        let isMagic = FS.lexists(FS.join(mount, "AppUpgrade.oem")) || FS.lexists(FS.join(mount, "g80mod", "oem_stock"))
        let kind: String
        if isMagic {
            kind = "magic"
        } else if isMapCard(mount) {
            kind = "map_card"
        } else if FS.isDir(FS.join(mount, "g80apps")) {
            kind = "apps_card"
        } else {
            kind = "blank"
        }
        let medium = kind == "map_card" ? "sd" : "usb"
        let fw = isMagic ? "none" : try Factory.state(mount)
        let own = fw == "blocked" ? FS.join(mount, Factory.backup) : ownUpgradeXmlPath(mount, st.state, parsed.stash)
        let sw = own.flatMap { readXmlVersion($0) }
        let usage = FS.diskUsage(mount)
        var problems: [String] = []
        if isMagic {
            problems.append("magic card (AppUpgrade.oem / g80mod/oem_stock): refused")
        }
        if st.state == "disarming" {
            problems.append("half-disarmed card (power cut during car disarm): needs a re-arm")
        }
        if ["none", "disarmed", ""].contains(st.state) && Card.isOurs(FS.join(mount, "AppUpgrade")) {
            problems.append("root AppUpgrade is our installer without an armed STATE")
        }
        if st.g80cpOff {
            problems.append("Apps disabled on this card (g80cp_off present)")
        }
        let vers = Card.rootVerFiles(mount)
        if vers.count > 1 {
            problems.append("multiple .ver files at card root (\(vers.count))")
        }
        var versions: [String: String] = [:]
        var names: [String: String] = [:]
        for a in st.apps {
            if let v = installedVersion(FS.join(mount, "g80apps", a)) { versions[a] = v }
            if let n = appName(FS.join(mount, "g80apps", a)) { names[a] = n }
        }
        return CardInfo(mount: mount, kind: kind, medium: medium, cardSwVersion: sw, cardState: st.state,
                        action: st.action, apps: st.apps, g80cpOff: st.g80cpOff,
                        armedShellVersion: parsed.armedShell, armedLauncherVersion: parsed.armedLauncher,
                        carReport: newestCarReport(mount), freeBytes: usage.free, totalBytes: usage.total,
                        problems: problems, appVersions: versions, appNames: names,
                        appOrder: appOrder(mount), factoryUpdate: fw)
    }
}
