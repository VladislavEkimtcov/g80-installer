// Block the factory software update a map card carries: g80installer/factory.py (the reasons are there).
import Foundation

// feature: card.factory_block
enum Factory {
    static let xml = ".lge.upgrade.xml"
    static let backup = ".g80_factory_upgrade.xml"

    // Latin-1 maps every byte to one character and back, so whatever else is in the file is kept as it is.
    private static func text(_ d: Data) -> String { return String(data: d, encoding: .isoLatin1)! }

    /// The manifest with a version older than any car's; every other byte is kept.
    static func blockedManifest(_ data: Data) throws -> Data {
        var s = text(data)
        if !regexMatches("<version>[^<]*\\.[0-9]+</version>", s) {
            throw CardError("no usable <version> in \(xml)")
        }
        let re = try NSRegularExpression(pattern: "(<(version|versionCountry)>[^<]*\\.)([0-9]+)(?=</\\2>)")
        for m in re.matches(in: s, range: NSRange(s.startIndex..., in: s)).reversed() {
            let r = Range(m.range(at: 3), in: s)!
            s.replaceSubrange(r, with: String(repeating: "0", count: m.range(at: 3).length))
        }
        s = s.replacingOccurrences(of: "<build-date>[^<]*</build-date>", with: "<build-date>2000-01-01</build-date>",
                                   options: .regularExpression)
        return s.data(using: .isoLatin1)!
    }

    static func isBlockedManifest(_ data: Data) -> Bool {
        return regexMatches("<version>[^<]*\\.0+</version>", text(data))
    }

    private static func read(_ p: String) -> Data? {
        return FS.isFile(p) ? try? FS.readData(p) : nil
    }

    private static func stashed(_ root: String) -> String { return FS.join(root, "g80apps", ".installer", "stash", xml) }
    private static func statePath(_ root: String) -> String { return FS.join(root, "g80apps", ".installer", "STATE") }

    /// Where the card's own manifest is now: the stash of an armed card, else the root; nil when it has none.
    static func ownManifest(_ root: String) throws -> String? {
        let st = try Card.state(root).state
        let atRoot = FS.join(root, xml)
        if st == "armed" || st == "disarming" {
            if FS.isFile(stashed(root)) { return stashed(root) }
            // a disarm cut off after its first step: the card's own manifest is back at the root
            guard let data = read(atRoot) else { return nil }
            let sha = Hash.sha256Hex(data)
            if Card.parseStateFile(statePath(root)).stash.contains(where: { $0.0 == xml && $0.1 == sha }) { return atRoot }
            if let saved = read(FS.join(root, backup)) {
                if data == saved { return atRoot }
                if let b = try? blockedManifest(saved), data == b { return atRoot }
            }
            return nil
        }
        return FS.isFile(atRoot) && !Card.isOurs(FS.join(root, "AppUpgrade")) ? atRoot : nil
    }

    /// "open": the car can offer the card's factory update; "blocked": it cannot; "none": the card has none.
    static func state(_ root: String) throws -> String {
        guard let own = try ownManifest(root), let data = read(own) else { return "none" }
        return isBlockedManifest(data) ? "blocked" : "open"
    }

    /// The card's own manifest went from old to new: a second copy left in the stash and STATE follow.
    private static func follow(_ root: String, _ own: String, _ old: Data, _ new: Data) throws {
        let left = stashed(root)
        if left != own, read(left) == old {
            try FS.writePlain(left, new, mode: 0o644)
        }
        guard let data = read(statePath(root)) else { return }
        let s = text(data)
        let changed = s.replacingOccurrences(of: "(?m)^(stash \\.lge\\.upgrade\\.xml )[0-9a-f]{64}",
                                             with: "$1" + Hash.sha256Hex(new), options: .regularExpression)
        if changed != s {
            try FS.writePlain(statePath(root), changed.data(using: .isoLatin1)!, mode: 0o644)
        }
    }

    /// Block the card's factory update. Returns (path, sha256) to verify; [] when the card has none.
    @discardableResult
    static func block(_ root: String) throws -> [(String, String)] {
        guard let own = try ownManifest(root) else { return [] }
        let data = try FS.readData(own)
        let bak = FS.join(root, backup)
        if isBlockedManifest(data) {
            guard let saved = read(bak), try blockedManifest(saved) == data else {
                throw CardError("\(backup) does not belong to the card's \(xml)")
            }
            try follow(root, own, saved, data)
            return [(own, Hash.sha256Hex(data)), (bak, Hash.sha256Hex(saved))]
        }
        let new = try blockedManifest(data)
        // the original first: from here on it is never the only copy that is being replaced
        try FS.writePlain(bak, data, mode: 0o644)
        try FS.writePlain(own, new, mode: 0o644)
        try follow(root, own, data, new)
        return [(own, Hash.sha256Hex(new)), (bak, Hash.sha256Hex(data))]
    }

    /// Put the card's own manifest back byte for byte (also after a block that was cut off half way).
    static func unblock(_ root: String) throws {
        guard let own = try ownManifest(root) else { return }
        let bak = FS.join(root, backup)
        let saved = read(bak)
        var data = try FS.readData(own)
        if isBlockedManifest(data) {
            guard let s = saved, try blockedManifest(s) == data else {
                throw CardError("the card's own \(xml) is blocked and its original (\(backup)) is lost; restore it from a card backup")
            }
            try FS.writePlain(own, s, mode: 0o644)
            data = s
        }
        if let s = saved {
            if s == data { try follow(root, own, try blockedManifest(s), s) }
            try FS.remove(bak)      // not needed any more, or left from another map package
        }
    }
}
