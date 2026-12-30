// Source index parsing and validation (spec 91 section 2): g80card/index.py.
import Foundation

struct IndexError: Error, CustomStringConvertible {
    let description: String
    init(_ d: String) { description = d }
}

/// An entry of the default source's list of third-party sources (spec 91 section 5).
struct ListedSource {
    let url: String
    let name: String
    let maintainer: String
    let repo: String
    let description: String
    let pubkeyText: String
}

// feature: sources.third_party
/// community.json: g80card/community.py. One bad entry refuses the whole list, as in index.json.
enum SourceList {
    static func text(_ e: Meta, _ field: String, _ limit: Int, _ at: String) throws -> String {
        guard let s = e[field] as? String, !s.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw IndexError("\(at).\(field)': must be a non-empty string")
        }
        if s.unicodeScalars.count > limit || s.unicodeScalars.contains(where: { $0.value < 32 || $0.value == 127 }) {
            throw IndexError("\(at).\(field)': at most \(limit) characters, on one line")
        }
        return s
    }

    static func parse(_ data: Data) throws -> [ListedSource] {
        guard String(data: data, encoding: .utf8) != nil, let obj = (try? JSON.parse(data)) as? Meta else {
            throw IndexError("rule 'json': invalid JSON")
        }
        guard let f = JSON.intValue(obj["format"]) else {
            throw IndexError("rule 'format': must be integer 1")
        }
        if f != 1 {
            throw IndexError("rule 'format': this list needs a newer installer (format \(f))")
        }
        try SourceIndex.validateUTCTimestamp(obj["updated"])
        guard let entries = obj["sources"] as? [Any] else {
            throw IndexError("rule 'sources': must be a list")
        }
        var seen = Set<String>()
        var out: [ListedSource] = []
        for (i, raw) in entries.enumerated() {
            let at = "rule 'sources[\(i)]"
            guard let e = raw as? Meta else {
                throw IndexError("\(at)': entry must be a JSON object")
            }
            let name = try text(e, "name", 60, at)
            let maintainer = try text(e, "maintainer", 60, at)
            let description = try text(e, "description", 200, at)
            try SourceIndex.validateHttpsURL(e["url"], "\(at).url'")
            let url = e["url"] as! String
            if !url.hasSuffix("/") || url.contains("?") || url.contains("#") {
                throw IndexError("\(at).url': must be the source's base address, ending in '/'")
            }
            try SourceIndex.validateHttpsURL(e["repo"], "\(at).repo'")
            guard let key = e["pubkey"] as? String, !key.isEmpty,
                  !key.unicodeScalars.contains(where: { CharacterSet.whitespacesAndNewlines.contains($0) }) else {
                throw IndexError("\(at).pubkey': must be the base64 line of the source's .pub file")
            }
            let pub = "untrusted comment: minisign public key\n\(key)\n"
            do {
                _ = try Minisign.parsePubkey(pub)
            } catch {
                throw IndexError("\(at).pubkey': \(error)")
            }
            if !seen.insert(Sources.key(url)).inserted {
                throw IndexError("rule 'unique url': \(url) is listed twice")
            }
            out.append(ListedSource(url: url, name: name, maintainer: maintainer, repo: e["repo"] as! String,
                                    description: description, pubkeyText: pub))
        }
        return out
    }

    static func verifyAndParse(_ data: Data, minisig: String, pubkey: String) throws -> [ListedSource] {
        try Minisign.verify(data, minisig: minisig, pubkey: pubkey)
        return try parse(data)
    }
}

enum SourceIndex {
    static func validateUTCTimestamp(_ v: Any?) throws {
        guard let s = v as? String,
              regexMatches("^[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?([Zz]|[+-]00:00)$", s) else {
            throw IndexError("rule 'updated': expected ISO-8601 UTC time, got \(String(describing: v))")
        }
        // the calendar parts must exist (datetime.fromisoformat rejects 2026-02-30)
        let digits = s.prefix(19).replacingOccurrences(of: "t", with: "T")
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.timeZone = TimeZone(identifier: "UTC")
        f.dateFormat = "yyyy-MM-dd'T'HH:mm:ss"
        f.isLenient = false
        guard let d = f.date(from: digits), f.string(from: d) == digits else {
            throw IndexError("rule 'updated': invalid ISO-8601 UTC time '\(s)'")
        }
        // "-00:00" is UTC too, as Python reads it
    }

    static func validateHttpsURL(_ v: Any?, _ rule: String, requireG80pkg: Bool = false) throws {
        guard let s = v as? String, s.hasPrefix("https://") else {
            throw IndexError("\(rule): must be an https:// URL, got \(String(describing: v))")
        }
        if s.unicodeScalars.contains(where: { CharacterSet.whitespacesAndNewlines.contains($0) }) {
            throw IndexError("\(rule): URL must not contain whitespace: '\(s)'")
        }
        let rest = s.dropFirst("https://".count)
        let host = rest.split(separator: "/", maxSplits: 1, omittingEmptySubsequences: false).first.map(String.init) ?? ""
        let netloc = host.split(separator: "?", maxSplits: 1).first.map(String.init) ?? ""
        if netloc.split(separator: "#").first.map(String.init)?.isEmpty ?? true {
            throw IndexError("\(rule): invalid https:// URL '\(s)'")
        }
        if requireG80pkg && !s.hasSuffix(".g80pkg") {
            throw IndexError("\(rule): package URL must end in .g80pkg, got '\(s)'")
        }
    }

    static func validateEntry(_ raw: Any, _ idx: Int) throws -> Meta {
        guard var e = raw as? Meta else {
            throw IndexError("rule 'packages[\(idx)]': entry must be a JSON object")
        }
        guard let type = e["type"] as? String, type == "app" || type == "system" else {
            throw IndexError("rule 'packages[\(idx)].type': must be 'app' or 'system'")
        }
        if type == "app" {
            if !Package.isValidAppId(e["id"]) {
                throw IndexError("rule 'packages[\(idx)].id': invalid app id")
            }
        } else if (e["id"] as? String) != "g80.core" {
            throw IndexError("rule 'packages[\(idx)].id': system package id must be 'g80.core'")
        }
        if !Semver.isValid(e["version"]) {
            throw IndexError("rule 'packages[\(idx)].version': invalid semver")
        }
        try validateHttpsURL(e["url"], "rule 'packages[\(idx)].url'", requireG80pkg: true)
        if !Package.isSha256(e["sha256"]) {
            throw IndexError("rule 'packages[\(idx)].sha256': must be 64 lower-case hex chars")
        }
        guard let size = JSON.intValue(e["size"]), size > 0 else {
            throw IndexError("rule 'packages[\(idx)].size': must be a positive integer")
        }
        _ = size
        var req: [String: String] = [:]
        if e.keys.contains("requires") {
            guard let r = e["requires"] as? [String: Any] else {
                throw IndexError("rule 'packages[\(idx)].requires': must be an object")
            }
            for (k, v) in r {
                guard let s = v as? String, s.hasPrefix(">="), Semver.isValid(String(s.dropFirst(2))) else {
                    throw IndexError("rule 'packages[\(idx)].requires': entry '\(k)' must use '>=' semver")
                }
                req[k] = s
            }
        }
        var cars: [String] = []
        if e.keys.contains("cars") {
            guard let c = e["cars"] as? [Any], c.allSatisfy({ $0 is String }) else {
                throw IndexError("rule 'packages[\(idx)].cars': must be a list of strings")
            }
            cars = c as! [String]
        }
        var media = Package.allowedMedia
        if e.keys.contains("media") {
            guard let m = e["media"] as? [Any], !m.isEmpty,
                  m.allSatisfy({ ($0 as? String).map { Package.allowedMedia.contains($0) } ?? false }) else {
                throw IndexError("rule 'packages[\(idx)].media': must be a non-empty subset of ('sd', 'usb')")
            }
            media = m as! [String]
        }
        if e.keys.contains("name") {
            guard let n = e["name"] as? String, !n.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
                throw IndexError("rule 'packages[\(idx)].name': must be a non-empty string")
            }
        }
        if e.keys.contains("description") && !(e["description"] is String) {
            throw IndexError("rule 'packages[\(idx)].description': must be a string")
        }
        if e.keys.contains("icon_url") {
            try validateHttpsURL(e["icon_url"], "rule 'packages[\(idx)].icon_url'")
        }
        e["requires"] = req
        e["cars"] = cars
        e["media"] = media
        return e
    }

    static func parse(_ data: Data) throws -> Meta {
        guard String(data: data, encoding: .utf8) != nil else {
            throw IndexError("rule 'utf-8': invalid UTF-8 in index.json")
        }
        let raw: Any
        do {
            raw = try JSON.parse(data)
        } catch {
            throw IndexError("rule 'json': invalid JSON: \(error.localizedDescription)")
        }
        guard var obj = raw as? Meta else {
            throw IndexError("rule 'json': index must be a JSON object")
        }
        guard obj.keys.contains("format") else {
            throw IndexError("rule 'format': missing required field 'format'")
        }
        if let f = JSON.intValue(obj["format"]) {
            if f != 1 {
                throw IndexError("rule 'format': this source needs a newer installer (format \(f))")
            }
        } else {
            throw IndexError("rule 'format': must be integer 1")
        }
        guard let name = obj["name"] as? String, !name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw IndexError("rule 'name': must be a non-empty string")
        }
        if obj.keys.contains("maintainer") && !(obj["maintainer"] is String) {
            throw IndexError("rule 'maintainer': must be a string")
        }
        try validateUTCTimestamp(obj["updated"])
        guard let pkgs = obj["packages"] as? [Any] else {
            throw IndexError("rule 'packages': must be a list")
        }
        var seen = Set<String>()
        var out: [Meta] = []
        for (i, raw) in pkgs.enumerated() {
            let e = try validateEntry(raw, i)
            let key = "\(e["id"]!)\u{0}\(e["version"]!)"
            if seen.contains(key) {
                throw IndexError("rule 'unique (id, version)': duplicate entry for '\(e["id"]!)' '\(e["version"]!)'")
            }
            seen.insert(key)
            out.append(e)
        }
        obj["packages"] = out
        return obj
    }

    static func verifyAndParse(_ index: Data, minisig: String, pubkey: String) throws -> Meta {
        try Minisign.verify(index, minisig: minisig, pubkey: pubkey)
        return try parse(index)
    }
}
