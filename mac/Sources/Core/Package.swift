// .g80pkg reading, validation and packing (spec 90 section 1): g80card/pkg.py.
import Foundation

struct PackageError: Error, CustomStringConvertible {
    let description: String
    init(_ d: String) { description = d }
}

typealias Meta = [String: Any]

struct Semver: Comparable, CustomStringConvertible {
    let major: Int
    let minor: Int
    let patch: Int

    static func < (a: Semver, b: Semver) -> Bool {
        return (a.major, a.minor, a.patch) < (b.major, b.minor, b.patch)
    }

    var description: String { return "\(major).\(minor).\(patch)" }

    static func isValid(_ v: Any?) -> Bool {
        guard let s = v as? String, s.unicodeScalars.allSatisfy({ $0.isASCII }) else { return false }
        return regexMatches("^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)$", s)
    }

    /// parse_semver: PackageError when invalid.
    static func parse(_ s: String) throws -> Semver {
        guard isValid(s) else {
            throw PackageError("invalid semver version: '\(s)'")
        }
        let p = s.split(separator: ".").map { Int($0) ?? Int.max }
        return Semver(major: p[0], minor: p[1], patch: p[2])
    }
}

enum Package {
    static let allowedMedia = ["sd", "usb"]
    static let maxCardPathLen = 200

    static func isValidAppId(_ v: Any?) -> Bool {
        guard let s = v as? String, s.unicodeScalars.allSatisfy({ $0.isASCII }) else { return false }
        return regexMatches("^[a-z][a-z0-9_]{0,30}$", s)
    }

    static func isSha256(_ v: Any?) -> Bool {
        guard let s = v as? String else { return false }
        return regexMatches("^[0-9a-f]{64}$", s)
    }

    static func cardPathForEntry(_ type: String, _ id: String, _ entry: String) -> String {
        let rel = String(entry.dropFirst("payload/".count))
        if type == "app" {
            return "g80apps/\(id)/\(rel)"
        }
        if rel == "AppUpgrade" {
            return "AppUpgrade"
        }
        if rel.hasPrefix("installer/") {
            return "g80apps/.installer/" + rel.dropFirst("installer/".count)
        }
        return "g80apps/\(rel)"
    }

    static func validateEntryName(_ name: String) throws {
        if name.isEmpty {
            throw PackageError("empty zip entry name")
        }
        if !name.unicodeScalars.allSatisfy({ $0.isASCII }) {
            throw PackageError("non-ASCII entry name: '\(name)'")
        }
        if name.contains("\\") {
            throw PackageError("backslash in entry name: '\(name)'")
        }
        if name.hasPrefix("/") {
            throw PackageError("leading slash in entry name: '\(name)'")
        }
        let parts = name.components(separatedBy: "/")
        if parts.contains("") {
            throw PackageError("empty path component in entry name: '\(name)'")
        }
        if parts.contains("..") || parts.contains(".") {
            throw PackageError("disallowed '.' or '..' component in entry name: '\(name)'")
        }
        if parts.contains(where: { $0.hasPrefix("._") }) {
            throw PackageError("entry name component starts with '._': '\(name)'")
        }
        if name == "package.json" || name == "icon.png" {
            return
        }
        if name.hasPrefix("payload/") && name.count > "payload/".count {
            return
        }
        throw PackageError("unexpected zip entry '\(name)' (only package.json, icon.png, payload/ allowed)")
    }

    static func validateZipInfo(_ info: ZipEntryInfo) throws {
        try validateEntryName(info.filename)
        if info.isDir {
            throw PackageError("directory entry not allowed: '\(info.filename)'")
        }
        let unixType = info.unixMode & 0o170000
        if unixType != 0 && unixType != 0o100000 {
            throw PackageError("non-regular file entry '\(info.filename)' (mode \(String(info.unixMode, radix: 8)))")
        }
        if unixType == 0 && (info.externalAttr & 0x10) != 0 {
            throw PackageError("directory attribute set on entry '\(info.filename)'")
        }
    }

    static func validateMetadata(_ raw: Any) throws -> Meta {
        guard let meta = raw as? Meta else {
            throw PackageError("package.json must be a JSON object")
        }
        if !(JSON.isInt(meta["format"]) && JSON.intValue(meta["format"]) == 1) {
            throw PackageError("package.json format must be 1, got \(String(describing: meta["format"]))")
        }
        guard let type = meta["type"] as? String, type == "app" || type == "system" else {
            throw PackageError("package.json type must be 'app' or 'system'")
        }
        if type == "app" {
            if !isValidAppId(meta["id"]) {
                throw PackageError("invalid app id \(String(describing: meta["id"]))")
            }
        } else if (meta["id"] as? String) != "g80.core" {
            throw PackageError("system package id must be 'g80.core'")
        }
        guard let name = meta["name"] as? String, !name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw PackageError("package.json name must be a non-empty string")
        }
        if !Semver.isValid(meta["version"]) {
            throw PackageError("package.json version must be MAJOR.MINOR.PATCH")
        }
        guard let sizeKb = JSON.intValue(meta["size_kb"]), sizeKb >= 0 else {
            throw PackageError("package.json size_kb must be a non-negative integer")
        }
        if meta.keys.contains("min_free_mb") {
            guard let mf = JSON.intValue(meta["min_free_mb"]), mf >= 0 else {
                throw PackageError("package.json min_free_mb must be a non-negative integer")
            }
        }
        if meta.keys.contains("requires") {
            guard let req = meta["requires"] as? [String: Any] else {
                throw PackageError("package.json requires must be an object")
            }
            for (k, v) in req {
                guard let s = v as? String, s.hasPrefix(">=") else {
                    throw PackageError("package.json requires entry '\(k)' must use '>='")
                }
                _ = try Semver.parse(String(s.dropFirst(2)))
            }
        }
        if meta.keys.contains("cars") {
            guard let cars = meta["cars"] as? [Any], cars.allSatisfy({ $0 is String }) else {
                throw PackageError("package.json cars must be a list of strings")
            }
        }
        if meta.keys.contains("media") {
            guard let media = meta["media"] as? [Any], !media.isEmpty,
                  media.allSatisfy({ ($0 as? String).map { allowedMedia.contains($0) } ?? false }) else {
                throw PackageError("package.json media must be a non-empty subset of ('sd', 'usb')")
            }
        }
        for opt in ["description", "maintainer", "homepage"] where meta.keys.contains(opt) {
            if !(meta[opt] is String) {
                throw PackageError("package.json \(opt) must be a string")
            }
        }
        guard let files = meta["files"] as? [String: Any] else {
            throw PackageError("package.json files must be an object")
        }
        for (k, v) in files {
            if !k.hasPrefix("payload/") || k.count <= "payload/".count {
                throw PackageError("package.json files key must be 'payload/...', got '\(k)'")
            }
            if !isSha256(v) {
                throw PackageError("package.json files['\(k)'] must be a 64-char hex sha256")
            }
        }
        _ = sizeKb
        return meta
    }

    /// read_package / check_package: every spec 90 section 1 rule; returns package.json.
    static func read(_ path: String) throws -> Meta {
        if !FS.isFile(path) {
            throw PackageError("package not found: \(path)")
        }
        let zip: ZipReader
        do {
            zip = try ZipReader(path: path)
        } catch {
            throw PackageError("cannot open zip \(path): \(error)")
        }
        var seen = Set<String>()
        var payload: [ZipEntryInfo] = []
        var hasPkgJson = false
        for info in zip.entries {
            if seen.contains(info.filename) {
                throw PackageError("duplicate zip entry: '\(info.filename)'")
            }
            seen.insert(info.filename)
            try validateZipInfo(info)
            if info.filename == "package.json" {
                hasPkgJson = true
            } else if info.filename.hasPrefix("payload/") {
                payload.append(info)
            }
        }
        if !hasPkgJson {
            throw PackageError("missing package.json")
        }
        let metaRaw: Any
        do {
            let d = try zip.read("package.json")
            guard String(data: d, encoding: .utf8) != nil else {
                throw PackageError("invalid package.json: not UTF-8")
            }
            metaRaw = try JSON.parse(d)
        } catch let e as PackageError {
            throw e
        } catch {
            throw PackageError("invalid package.json: \(error)")
        }
        let meta = try validateMetadata(metaRaw)
        let type = meta["type"] as! String
        let id = meta["id"] as! String
        let files = meta["files"] as! [String: Any]
        let zipNames = Set(payload.map { $0.filename })
        let listed = Set(files.keys)
        if zipNames != listed {
            let missing = sortedByCodePoint(Array(listed.subtracting(zipNames))).prefix(3)
            let unlisted = sortedByCodePoint(Array(zipNames.subtracting(listed))).prefix(3)
            throw PackageError("payload/files mismatch: missing_in_zip=\(Array(missing)), unlisted=\(Array(unlisted))")
        }
        for info in payload {
            let cardPath = cardPathForEntry(type, id, info.filename)
            if cardPath.count >= maxCardPathLen {
                throw PackageError("card path exceeds \(maxCardPathLen - 1) chars (\(cardPath.count)): '\(cardPath)'")
            }
            let data: Data
            do {
                data = try zip.read(info)
            } catch {
                throw PackageError("cannot read '\(info.filename)': \(error)")
            }
            let digest = Hash.sha256Hex(data)
            if digest != (files[info.filename] as! String) {
                throw PackageError("sha256 mismatch for '\(info.filename)': expected \(files[info.filename]!), got \(digest)")
            }
        }
        if seen.contains("icon.png") {
            do {
                _ = try zip.read("icon.png")
            } catch {
                throw PackageError("cannot read icon.png: \(error)")
            }
        }
        return meta
    }

    static func check(_ path: String) throws -> Meta {
        return try read(path)
    }

    /// write_reproducible_zip: sorted entries, 1980-01-01, 0o100755/0o100644, atomic.
    static func writeReproducibleZip(_ out: String, _ entries: [(String, Data, Bool)]) throws {
        let w = ZipWriter()
        for (name, data, exec) in entries.sorted(by: { codePointLess($0.0, $1.0) }) {
            w.add(name, data, mode: exec ? 0o100755 : 0o100644)
        }
        let tmp = FS.join(FS.dirname(out), ".g80pkg.\(getpid()).\(UUID().uuidString.prefix(8)).tmp")
        try FS.writePlain(tmp, w.finish(), mode: 0o644)
        do {
            try FS.rename(tmp, out)
        } catch {
            try? FS.remove(tmp)
            throw error
        }
    }

    /// pack_app's file filter: no obj/, *.dSYM, dot dirs, root save/, *.o, dot files, symlinks.
    static func collectAppFiles(_ buildDir: String) throws -> [(String, String, Bool)] {
        var results: [(String, String, Bool)] = []
        try FS.walk(buildDir) { dir, dirs, files in
            let relRoot = dir == buildDir ? "" : String(dir.dropFirst(buildDir.count + 1))
            var kept: [String] = []
            for d in dirs {
                let full = FS.join(dir, d)
                if FS.isSymlink(full) { continue }
                if d == "obj" || d.hasSuffix(".dSYM") || d.hasPrefix(".") { continue }
                if relRoot.isEmpty && d == "save" { continue }
                kept.append(d)
            }
            for f in files {
                let full = FS.join(dir, f)
                if !FS.isRegularNoFollow(full) { continue }
                if f.hasSuffix(".o") || f.hasPrefix(".") { continue }
                let rel = relRoot.isEmpty ? f : relRoot + "/" + f
                results.append((rel, full, FS.isExecutableNoFollow(full)))
            }
            return kept
        }
        return results.sorted { codePointLess($0.0, $1.0) }
    }

    /// pack_app with no overrides (the installer packs apps it keeps on a card during a restore).
    static func packApp(_ buildDir: String, _ out: String, version versionOverride: String? = nil) throws -> Meta {
        if !FS.isDir(buildDir) {
            throw PackageError("app build directory does not exist: \(buildDir)")
        }
        let appJsonPath = FS.join(buildDir, "app.json")
        if !FS.isFile(appJsonPath) || FS.isSymlink(appJsonPath) {
            throw PackageError("missing app.json in \(buildDir)")
        }
        guard let appMeta = (try? JSON.parse(FS.readData(appJsonPath))) as? Meta else {
            throw PackageError("invalid app.json in \(buildDir)")
        }
        guard isValidAppId(appMeta["id"]), let appId = appMeta["id"] as? String else {
            throw PackageError("invalid app id in app.json")
        }
        guard let appName = appMeta["name"] as? String, !appName.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw PackageError("app.json must have a non-empty string 'name'")
        }
        let version: String
        if let o = versionOverride {
            guard Semver.isValid(o) else {
                throw PackageError("invalid --version '\(o)' (expected MAJOR.MINOR.PATCH)")
            }
            version = o
        } else if appMeta["version"] == nil || appMeta["version"] is NSNull {
            version = "0.0.0"
        } else if let n = JSON.intValue(appMeta["version"]), n >= 0 {
            version = "\(n).0.0"
        } else if let s = appMeta["version"] as? String, Semver.isValid(s) {
            version = s
        } else {
            throw PackageError("unsupported version in app.json")
        }
        var media = ["sd", "usb"]
        if appMeta.keys.contains("media") {
            guard let m = appMeta["media"] as? [Any] else {
                throw PackageError("app.json media must be a list")
            }
            media = m.map { "\($0)" }
        }
        if media.isEmpty || !media.allSatisfy({ allowedMedia.contains($0) }) {
            throw PackageError("invalid media \(media) (allowed: sd, usb)")
        }
        var cars: [String] = []
        if appMeta.keys.contains("cars") {
            guard let c = appMeta["cars"] as? [Any], c.allSatisfy({ $0 is String }) else {
                throw PackageError("app.json cars must be a list of strings")
            }
            cars = c as! [String]
        }
        var minFree = 0
        if let raw = appMeta["min_free_mb"] {
            guard JSON.isNumber(raw), let n = raw as? NSNumber, n.doubleValue >= 0 else {
                throw PackageError("invalid min_free_mb in app.json")
            }
            minFree = Int(n.doubleValue)
        }
        let collected = try collectAppFiles(buildDir)
        if collected.isEmpty {
            throw PackageError("no files found to pack in \(buildDir)")
        }
        var files: [String: Any] = [:]
        var entries: [(String, Data, Bool)] = []
        var total = 0
        for (rel, full, exec) in collected {
            let arc = "payload/" + rel
            try validateEntryName(arc)
            let cp = cardPathForEntry("app", appId, arc)
            if cp.count >= maxCardPathLen {
                throw PackageError("card path too long (\(cp.count) >= \(maxCardPathLen)): '\(cp)'")
            }
            let data = try FS.readData(full)
            total += data.count
            files[arc] = Hash.sha256Hex(data)
            entries.append((arc, data, exec))
        }
        let icon = FS.join(buildDir, "data", "icon.png")
        if FS.isFile(icon) && !FS.isSymlink(icon) && FS.isRegularNoFollow(icon) {
            entries.append(("icon.png", try FS.readData(icon), FS.isExecutableNoFollow(icon)))
        }
        var meta: Meta = [
            "format": 1, "id": appId, "name": appName, "version": version, "type": "app",
            "cars": cars, "media": media, "size_kb": (total + 1023) / 1024, "min_free_mb": minFree, "files": files,
        ]
        if let req = appMeta["requires"] {
            meta["requires"] = req
        }
        for opt in ["description", "maintainer", "homepage"] {
            if let s = appMeta[opt] as? String {
                meta[opt] = s
            }
        }
        _ = try validateMetadata(meta)
        let json = JSON.dumpsPython(meta) + "\n"
        entries.append(("package.json", Data(json.utf8), false))
        try writeReproducibleZip(out, entries)
        return try check(out)
    }
}
