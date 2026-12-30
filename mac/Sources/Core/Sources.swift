// Package sources: fetch, minisign verify, TOFU pinning (spec 91): g80installer/sources.py.
// sources.json is the same file, in the same folder, as the Python reference writes.
import Foundation

struct SourceError: Error, CustomStringConvertible {
    let description: String
    init(_ d: String) { description = d }
}

struct Source {
    let url: String
    let name: String
    let pubkeyText: String?
    let pinned: Bool
    let keyId: String?
    let isDefault: Bool
}

enum Config {
    /// ~/Library/Application Support/G80 Apps (get_config_dir on darwin).
    static var defaultDir: String {
        return FS.join(NSHomeDirectory(), "Library", "Application Support", "G80 Apps")
    }
}

// feature: sources.default, sources.tofu
enum Sources {
    static let defaultURL = "https://VladislavEkimtcov.github.io/g80-source/"
    static let defaultName = "G80 Apps"
    static let maxIndexBytes = 1024 * 1024
    static let timeout: TimeInterval = 15
    static let placeholderMarker = "the default source has no key yet"

    /// The bundled key (Resources/default.pub, copied from g80installer/keys/default.pub at build time).
    /// G80_DEFAULT_PUBKEY_FILE replaces it, as in the reference (tests keep off the network that way).
    static var defaultPubkeyPath: String {
        if let o = ProcessInfo.processInfo.environment["G80_DEFAULT_PUBKEY_FILE"], !o.isEmpty {
            return o
        }
        return Bundle.main.path(forResource: "default", ofType: "pub") ?? ""
    }

    static func loadDefaultPubkey() throws -> String {
        let p = defaultPubkeyPath
        guard !p.isEmpty, FS.isFile(p), let text = try? FS.readTextReplacing(p) else {
            throw SourceError(placeholderMarker)
        }
        if text.contains(placeholderMarker) || text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            throw SourceError(placeholderMarker)
        }
        let lines = pySplitLines(text).filter {
            !$0.trimmingCharacters(in: .whitespaces).isEmpty && !$0.trimmingCharacters(in: .whitespaces).hasPrefix("#")
        }
        if lines.count < 2 {
            throw SourceError(placeholderMarker)
        }
        do {
            _ = try Minisign.parsePubkey(text)
        } catch {
            throw SourceError("invalid default public key: \(error)")
        }
        return text
    }

    static func normalize(_ raw0: String) -> String {
        var raw = raw0.trimmingCharacters(in: .whitespacesAndNewlines)
        if raw.hasPrefix("https://") || raw.hasPrefix("http://") || raw.hasPrefix("file://") {
            if raw.hasSuffix("/index.json") {
                raw = String(raw.dropLast("index.json".count))
            }
            if !raw.hasSuffix("/") {
                raw += "/"
            }
            return raw
        }
        return FS.resolve(raw)
    }

    /// What two source addresses are compared by: normalized, scheme and host in lower case (host names
    /// ignore case), so a lower-case spelling of the default source is the default source (source_key).
    static func key(_ raw: String) -> String {
        let norm = normalize(raw)
        guard !norm.hasPrefix("file://"), let sep = norm.range(of: "://") else { return norm }
        let rest = norm[sep.upperBound...]
        let hostEnd = rest.firstIndex(of: "/") ?? rest.endIndex
        return norm[..<sep.upperBound].lowercased() + rest[..<hostEnd].lowercased() + rest[hostEnd...]
    }

    static func isDefault(_ raw: String) -> Bool {
        return key(raw) == key(defaultURL)
    }

    static func localDir(_ source: String) -> String? {
        if source.hasPrefix("file://") {
            return URL(string: source)?.path ?? String(source.dropFirst("file://".count)).removingPercentEncoding
        }
        if !source.hasPrefix("http://") && !source.hasPrefix("https://") {
            return source
        }
        return nil
    }

    static func readBoundedFile(_ path: String, maxBytes: Int) throws -> Data {
        guard FS.isFile(path) else {
            throw SourceError("file not found: \(path)")
        }
        let size = FS.size(path)
        if size > maxBytes {
            throw SourceError("file \(path) exceeds \(maxBytes) byte limit (\(size) bytes)")
        }
        return try FS.readData(path)
    }

    static func fetchRelative(_ source: String, _ rel: String, maxBytes: Int = maxIndexBytes) throws -> Data {
        if let d = localDir(source) {
            return try readBoundedFile(FS.join(d, rel), maxBytes: maxBytes)
        }
        if source.hasPrefix("https://") {
            let target = URL(string: rel, relativeTo: URL(string: source))?.absoluteString ?? source + rel
            do {
                return try HTTP.get(target, maxBytes: maxBytes, timeout: timeout)
            } catch {
                throw SourceError("\(error)")
            }
        }
        throw SourceError("unsupported source URL (only https://, file://, or local folders allowed): \(source)")
    }

    static func discoverPubkey(_ source: String) throws -> String {
        if let d = localDir(source) {
            for c in ["key.pub", "g80-source.pub", "test.pub"] where FS.isFile(FS.join(d, c)) {
                return try FS.readTextReplacing(FS.join(d, c))
            }
            let pubs = sortedByCodePoint(((try? FS.listdir(d)) ?? []).filter { $0.hasSuffix(".pub") })
            if pubs.count == 1 {
                return try FS.readTextReplacing(FS.join(d, pubs[0]))
            }
            throw SourceError("no public key (.pub) found in \(d)")
        }
        for c in ["key.pub", "g80-source.pub"] {
            if let raw = try? fetchRelative(source, c, maxBytes: 16384), let s = String(data: raw, encoding: .utf8) {
                return s
            }
        }
        throw SourceError("no public key found at \(source) (provide a .pub key)")
    }

    static func sourcesFile(_ configDir: String) -> String {
        return FS.join(configDir, "sources.json")
    }

    static func loadPinned(_ configDir: String) throws -> [[String: Any]] {
        let sf = sourcesFile(configDir)
        guard FS.isFile(sf) else { return [] }
        let parsed: Any
        do {
            parsed = try JSON.parse(FS.readData(sf))
        } catch {
            throw SourceError("corrupt sources config \(sf): \(error)")
        }
        guard let list = parsed as? [Any] else {
            throw SourceError("corrupt sources config \(sf): expected JSON list")
        }
        return list.compactMap { $0 as? [String: Any] }
    }

    static func savePinned(_ records: [[String: Any]], _ configDir: String) throws {
        let sf = sourcesFile(configDir)
        try FS.mkdirs(configDir)
        let tmp = (sf as NSString).deletingPathExtension + ".tmp"
        try FS.writePlain(tmp, Data((JSON.dumpsPython(records) + "\n").utf8), mode: 0o644)
        try FS.rename(tmp, sf)
    }

    static func defaultSource() -> Source {
        var pub: String?
        var kid: String?
        if let p = try? loadDefaultPubkey() {
            pub = p
            kid = (try? Minisign.parsePubkey(p))?.keyIdHex
        }
        return Source(url: defaultURL, name: defaultName, pubkeyText: pub, pinned: true, keyId: kid, isDefault: true)
    }

    static func list(_ configDir: String) -> [Source] {
        var out = [defaultSource()]
        for rec in (try? loadPinned(configDir)) ?? [] {
            guard let url = rec["url"] as? String, !url.isEmpty else { continue }
            out.append(Source(url: url, name: (rec["name"] as? String) ?? url, pubkeyText: rec["pubkey_text"] as? String,
                              pinned: true, keyId: rec["key_id"] as? String, isDefault: false))
        }
        return out
    }

    static func findPinned(_ url: String, _ records: [[String: Any]]) -> [String: Any]? {
        let k = key(url)
        return records.first { ($0["url"] as? String).map { key($0) == k } ?? false }
    }

    /// The same signing key, whatever the comment line and line ends of the two .pub texts say (_same_key).
    static func sameKey(_ a: String?, _ b: String?) -> Bool {
        guard let a = a, let b = b, let ka = try? Minisign.parsePubkey(a), let kb = try? Minisign.parsePubkey(b) else {
            return false
        }
        return ka.keyId == kb.keyId && ka.publicKey == kb.publicKey
    }

    static func pin(_ url: String, name: String, pubkey: String, configDir: String) throws -> Source {
        let kid = try Minisign.parsePubkey(pubkey).keyIdHex
        var records = try loadPinned(configDir)
        if let ex = findPinned(url, records) {
            if !sameKey(ex["pubkey_text"] as? String, pubkey) {
                throw SourceError("key mismatch for pinned source \(url): pinned key \(ex["key_id"] ?? ""), got \(kid)")
            }
            return Source(url: url, name: (ex["name"] as? String) ?? name, pubkeyText: pubkey, pinned: true, keyId: kid, isDefault: false)
        }
        records.append(["url": url, "name": name, "key_id": kid, "pubkey_text": pubkey])
        try savePinned(records, configDir)
        return Source(url: url, name: name, pubkeyText: pubkey, pinned: true, keyId: kid, isDefault: false)
    }

    static func verifyIndex(_ url: String, pub: String) throws -> Meta {
        let idx = try fetchRelative(url, "index.json")
        let sig = try fetchRelative(url, "index.json.minisig")
        guard let sigText = String(data: sig, encoding: .utf8) else {
            throw SourceError("source verification failed for \(url): signature is not UTF-8")
        }
        do {
            return try SourceIndex.verifyAndParse(idx, minisig: sigText, pubkey: pub)
        } catch {
            throw SourceError("source verification failed for \(url): \(error)")
        }
    }

    /// add_source: TOFU, the index verified before the key is pinned.
    static func add(_ url0: String, pubkey: String?, name: String?, configDir: String) throws -> Source {
        let url = normalize(url0)
        if isDefault(url) {
            throw SourceError("cannot override the built-in default source")
        }
        let records = try loadPinned(configDir)
        let existing = findPinned(url, records)
        var pub = pubkey
        if pub == nil {
            if let p = existing?["pubkey_text"] as? String {
                pub = p
            } else {
                pub = try discoverPubkey(url)
            }
        }
        let pk: MinisignPublicKey
        do {
            pk = try Minisign.parsePubkey(pub!)
        } catch {
            throw SourceError("invalid public key: \(error)")
        }
        if let ex = existing, !sameKey(ex["pubkey_text"] as? String, pub) {
            throw SourceError("refusing key change for pinned source \(url) (pinned \(ex["key_id"] ?? ""), got \(pk.keyIdHex))")
        }
        let parsed = try verifyIndex(url, pub: pub!)
        return try pin(url, name: name ?? (parsed["name"] as? String) ?? url, pubkey: pub!, configDir: configDir)
    }

    static func remove(_ url0: String, configDir: String) throws -> Bool {
        let url = normalize(url0)
        if isDefault(url) {
            throw SourceError("cannot remove the default source")
        }
        let records = try loadPinned(configDir)
        let kept = records.filter { !(($0["url"] as? String).map { key($0) == key(url) } ?? false) }
        if kept.count == records.count {
            return false
        }
        try savePinned(kept, configDir)
        return true
    }

    // feature: sources.third_party
    /// fetch_listed: community.json, signed with the default source's key. `source` (a dev override) replaces
    /// the default source, with the key found there.
    static func fetchListed(_ source: String?) throws -> [ListedSource] {
        var base = defaultURL
        let pub: String
        if let s = source, !isDefault(s) {
            base = normalize(s)
            pub = try discoverPubkey(base)
        } else {
            pub = try loadDefaultPubkey()
        }
        let data = try fetchRelative(base, "community.json")
        let sig = try fetchRelative(base, "community.json.minisig")
        do {
            return try SourceList.verifyAndParse(data, minisig: String(data: sig, encoding: .utf8) ?? "", pubkey: pub)
        } catch {
            throw SourceError("list verification failed for \(base): \(error)")
        }
    }

    // feature: sources.first_wins
    /// package_owners: which index each package id comes from, the first that lists it (spec 91 section 6).
    static func packageOwners(_ indexes: [Meta]) -> [String: Int] {
        var owners: [String: Int] = [:]
        for (pos, idx) in indexes.enumerated() {
            for pkg in (idx["packages"] as? [Meta]) ?? [] {
                let id = (pkg["id"] as? String) ?? ""
                if owners[id] == nil { owners[id] = pos }
            }
        }
        return owners
    }

    /// fetch(): verify and parse a source's index. A pinned source refuses any other key.
    static func fetch(source: Source?, url urlIn: String?, configDir: String, pubkey: String? = nil,
                      allowTofu: Bool = true, pinOnTofu: Bool = true) throws -> Meta {
        let url: String
        let isDefault: Bool
        var pinnedPub: String?
        if let s = source {
            url = normalize(s.url)
            isDefault = s.isDefault || Sources.isDefault(url)
            pinnedPub = s.pinned ? s.pubkeyText : nil
        } else {
            url = normalize(urlIn ?? "")
            isDefault = Sources.isDefault(url)
        }
        let verifyPub: String
        var alreadyPinned = true
        if isDefault {
            verifyPub = try loadDefaultPubkey()
        } else {
            let records = try loadPinned(configDir)
            if let ex = findPinned(url, records), let p = ex["pubkey_text"] as? String {
                verifyPub = p
                if let passed = pubkey {
                    let kid: String
                    do {
                        kid = try Minisign.parsePubkey(passed).keyIdHex
                    } catch {
                        throw SourceError("invalid public key: \(error)")
                    }
                    if !sameKey(p, passed) {
                        throw SourceError("refusing key change for pinned source \(url) (pinned \(ex["key_id"] ?? ""), got \(kid))")
                    }
                }
            } else if let p = pinnedPub {
                verifyPub = p
            } else if allowTofu {
                verifyPub = try pubkey ?? discoverPubkey(url)
                alreadyPinned = false
            } else {
                throw SourceError("source \(url) has no pinned public key")
            }
        }
        let parsed = try verifyIndex(url, pub: verifyPub)
        if !alreadyPinned && pinOnTofu {
            _ = try pin(url, name: (parsed["name"] as? String) ?? url, pubkey: verifyPub, configDir: configDir)
        }
        return parsed
    }

    static func fetchLocalFolder(_ folder: String, configDir: String) throws -> (Meta, String) {
        let p = FS.resolve(folder)
        guard FS.isDir(p) else {
            throw SourceError("local source folder does not exist: \(folder)")
        }
        let pub = try discoverPubkey(p)
        let parsed = try fetch(source: nil, url: p, configDir: configDir, pubkey: pub, allowTofu: true, pinOnTofu: false)
        return (parsed, p)
    }
}

struct DownloadError: Error, CustomStringConvertible {
    let description: String
    init(_ d: String) { description = d }
}

// feature: download.verify
enum Download {
    static let maxOverhead = 1024 * 1024
    static let timeout: TimeInterval = 30

    static func validateEntry(_ e: Meta) throws -> (id: String, version: String, type: String, url: String, sha: String, size: Int) {
        guard let id = e["id"] as? String, !id.isEmpty else { throw DownloadError("index entry missing valid 'id'") }
        guard let v = e["version"] as? String, !v.isEmpty else { throw DownloadError("index entry missing valid 'version'") }
        guard let t = e["type"] as? String, t == "app" || t == "system" else { throw DownloadError("index entry invalid 'type'") }
        guard let u = e["url"] as? String, !u.isEmpty else { throw DownloadError("index entry missing 'url'") }
        guard let s = e["sha256"] as? String, s.count == 64 else { throw DownloadError("index entry missing valid 64-char 'sha256'") }
        guard let n = JSON.intValue(e["size"]), n > 0 else { throw DownloadError("index entry invalid 'size'") }
        return (id, v, t, u, s, n)
    }

    static func verifyFile(_ path: String, _ e: Meta) throws {
        let v = try validateEntry(e)
        let size = FS.size(path)
        if size != v.size {
            throw DownloadError("size mismatch for \(v.id) \(v.version): expected \(v.size) bytes, got \(size)")
        }
        let sha = try Hash.sha256File(path)
        if sha != v.sha {
            throw DownloadError("sha256 mismatch for \(v.id) \(v.version): expected \(v.sha), got \(sha)")
        }
        let meta: Meta
        do {
            meta = try Package.check(path)
        } catch {
            throw DownloadError("package validation failed for \(v.id) \(v.version): \(error)")
        }
        if (meta["id"] as? String) != v.id || (meta["version"] as? String) != v.version || (meta["type"] as? String) != v.type {
            throw DownloadError("package.json mismatch for \(v.id) \(v.version)")
        }
    }

    /// get(): the cached copy if it still verifies, else download (or copy from a local source) and verify.
    static func get(_ e: Meta, cacheDir: String, localDir: String?) throws -> String {
        let v = try validateEntry(e)
        try FS.mkdirs(cacheDir)
        let cached = FS.join(cacheDir, "\(v.sha).g80pkg")
        if FS.isFile(cached) {
            do {
                try verifyFile(cached, e)
                return cached
            } catch {
                try? FS.remove(cached)
            }
        }
        let maxBytes = v.size + maxOverhead
        let tmp = FS.join(cacheDir, ".tmp_\(v.sha)_\(getpid()).g80pkg")
        do {
            var local: String?
            if let ld = localDir {
                let fname = FS.basename(URL(string: v.url)?.path ?? v.url)
                if FS.isFile(FS.join(ld, fname)) {
                    local = FS.join(ld, fname)
                }
            } else if v.url.hasPrefix("file://") {
                local = URL(string: v.url)?.path
            }
            if let l = local {
                if FS.size(l) > maxBytes {
                    throw DownloadError("local package \(l) exceeds size cap (\(maxBytes) bytes)")
                }
                try FS.writePlain(tmp, try FS.readData(l))
            } else {
                if !v.url.hasPrefix("https://") {
                    throw DownloadError("refusing non-HTTPS package URL for \(v.id): '\(v.url)'")
                }
                do {
                    try HTTP.download(v.url, to: tmp, maxBytes: maxBytes, timeout: timeout)
                } catch {
                    throw DownloadError("\(error)")
                }
            }
            try verifyFile(tmp, e)
            try FS.rename(tmp, cached)
            return cached
        } catch {
            try? FS.remove(tmp)
            throw error
        }
    }
}
