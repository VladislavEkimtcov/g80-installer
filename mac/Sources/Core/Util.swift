// Small helpers shared by the card, package and installer code. Every helper here mirrors one Python idiom
// the reference (g80installer + g80card) relies on, so the ports stay readable side by side.
import Foundation

/// Python's sorted() on str: by code point, not by Swift's canonical String ordering.
func codePointLess(_ a: String, _ b: String) -> Bool {
    return a.unicodeScalars.lexicographicallyPrecedes(b.unicodeScalars)
}

func sortedByCodePoint(_ items: [String]) -> [String] {
    return items.sorted(by: codePointLess)
}

enum FS {
    /// Path.is_file(): follows symlinks.
    static func isFile(_ p: String) -> Bool {
        var st = stat()
        return stat(p, &st) == 0 && (st.st_mode & S_IFMT) == S_IFREG
    }

    /// Path.is_dir(): follows symlinks.
    static func isDir(_ p: String) -> Bool {
        var st = stat()
        return stat(p, &st) == 0 && (st.st_mode & S_IFMT) == S_IFDIR
    }

    /// Path.exists(): follows symlinks.
    static func exists(_ p: String) -> Bool {
        var st = stat()
        return stat(p, &st) == 0
    }

    /// os.path.lexists(): true for a dangling symlink too.
    static func lexists(_ p: String) -> Bool {
        var st = stat()
        return lstat(p, &st) == 0
    }

    static func isSymlink(_ p: String) -> Bool {
        var st = stat()
        return lstat(p, &st) == 0 && (st.st_mode & S_IFMT) == S_IFLNK
    }

    /// lstat() regular file (no symlink).
    static func isRegularNoFollow(_ p: String) -> Bool {
        var st = stat()
        return lstat(p, &st) == 0 && (st.st_mode & S_IFMT) == S_IFREG
    }

    static func isExecutableNoFollow(_ p: String) -> Bool {
        var st = stat()
        return lstat(p, &st) == 0 && (st.st_mode & 0o111) != 0
    }

    static func size(_ p: String) -> Int64 {
        var st = stat()
        return stat(p, &st) == 0 ? Int64(st.st_size) : 0
    }

    /// os.listdir(): names only, no "." / "..", unsorted. readdir(3), as Python does it: on a FAT card
    /// FileManager.contentsOfDirectory leaves out the "._" files, the very ones the sweep has to find.
    static func listdir(_ p: String) throws -> [String] {
        guard let dir = opendir(p) else {
            throw POSIXFailure(op: "opendir", path: p, code: errno)
        }
        defer { closedir(dir) }
        var names: [String] = []
        while true {
            errno = 0
            guard let e = readdir(dir) else {
                if errno != 0 { throw POSIXFailure(op: "readdir", path: p, code: errno) }
                return names
            }
            let nameOffset = MemoryLayout<dirent>.offset(of: \dirent.d_name)!
            let name = String(cString: UnsafeRawPointer(e).advanced(by: nameOffset).assumingMemoryBound(to: CChar.self))
            if name != "." && name != ".." { names.append(name) }
        }
    }

    static func join(_ parts: String...) -> String {
        return join(parts)
    }

    static func join(_ parts: [String]) -> String {
        var out = ""
        for part in parts where !part.isEmpty {
            if part.hasPrefix("/") || out.isEmpty {
                out = part
            } else if out.hasSuffix("/") {
                out += part
            } else {
                out += "/" + part
            }
        }
        return out
    }

    static func dirname(_ p: String) -> String {
        return (p as NSString).deletingLastPathComponent
    }

    static func basename(_ p: String) -> String {
        return (p as NSString).lastPathComponent
    }

    static func mkdirs(_ p: String) throws {
        try FileManager.default.createDirectory(atPath: p, withIntermediateDirectories: true, attributes: nil)
    }

    /// shutil.rmtree / unlink, whichever fits; missing is fine.
    static func remove(_ p: String) throws {
        if lexists(p) {
            try FileManager.default.removeItem(atPath: p)
        }
    }

    static func readData(_ p: String) throws -> Data {
        return try Data(contentsOf: URL(fileURLWithPath: p), options: [])
    }

    /// Text read the way Python's read_text(encoding="utf-8", errors="replace") reads it.
    static func readTextReplacing(_ p: String) throws -> String {
        let d = try readData(p)
        return String(decoding: d, as: UTF8.self)
    }

    /// The prefix of the temp file a write goes through. "._" names are what the card writer already ignores and
    /// sweeps (AppleDouble files), so a temp file left by a power cut is never taken for a card file.
    static let tempPrefix = "._g80w_"

    // feature: card.copy_first
    /// Copy-first write: the bytes go to a temp file beside the target, are fsynced and read back; only a copy
    /// that reads back the same replaces the target (one rename(2)), and the target is read back once more. A power
    /// cut leaves the old file or the new one, never half of either. No xattrs, so no "._" files on FAT.
    static func writePlain(_ p: String, _ data: Data, mode: mode_t = 0o644) throws {
        try mkdirs(dirname(p))
        let tmp = join(dirname(p), tempPrefix + basename(p))
        try? remove(tmp)
        try writeRaw(tmp, data, mode: mode)
        if (try? readData(tmp)) != data {
            try? remove(tmp)
            throw ReadBackError(path: p, what: "the copy read back different")
        }
        if Darwin.rename(tmp, p) != 0 {
            let e = errno
            try? remove(tmp)
            throw POSIXFailure(op: "rename", path: tmp + " -> " + p, code: e)
        }
        if (try? readData(p)) != data {
            throw ReadBackError(path: p, what: "read back different after it was put in place")
        }
    }

    // feature: card.copy_first
    /// Move by copying: the file is copied to its new place and read back there; only when the copy matches the
    /// original byte for byte is the original deleted. Never a bare rename or a cut-and-paste.
    static func moveVerified(_ from: String, _ to: String) throws {
        let data = try readData(from)
        try writePlain(to, data, mode: isExecutableNoFollow(from) ? 0o755 : 0o644)
        if (try? readData(from)) != data {
            throw ReadBackError(path: from, what: "changed while it was copied")
        }
        try remove(from)
        if lexists(from) {
            throw POSIXFailure(op: "unlink", path: from, code: EEXIST)
        }
    }

    /// open, write, fsync, close, chmod.
    private static func writeRaw(_ p: String, _ data: Data, mode: mode_t) throws {
        let fd = open(p, O_WRONLY | O_CREAT | O_TRUNC, 0o644)
        if fd < 0 {
            throw POSIXFailure(op: "open", path: p, code: errno)
        }
        var ok = true
        var err: Int32 = 0
        data.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in
            guard let base = raw.baseAddress else { return }
            var off = 0
            while off < raw.count {
                let n = write(fd, base + off, raw.count - off)
                if n < 0 {
                    if errno == EINTR { continue }
                    ok = false
                    err = errno
                    return
                }
                off += n
            }
        }
        if ok && fsync(fd) != 0 {
            ok = false
            err = errno
        }
        close(fd)
        if !ok {
            throw POSIXFailure(op: "write", path: p, code: err)
        }
        if chmod(p, mode) != 0 {
            throw POSIXFailure(op: "chmod", path: p, code: errno)
        }
    }

    /// rename(2): os.replace / shutil.move on one volume.
    static func rename(_ from: String, _ to: String) throws {
        if Darwin.rename(from, to) != 0 {
            throw POSIXFailure(op: "rename", path: from + " -> " + to, code: errno)
        }
    }

    /// shutil.move: rename, or copy + delete across volumes.
    static func move(_ from: String, _ to: String) throws {
        if Darwin.rename(from, to) == 0 {
            return
        }
        if errno != EXDEV {
            throw POSIXFailure(op: "rename", path: from + " -> " + to, code: errno)
        }
        let data = try readData(from)
        try writePlain(to, data, mode: isExecutableNoFollow(from) ? 0o755 : 0o644)
        try remove(from)
    }

    /// realpath() of an existing path, else the absolute, standardized path (Path.resolve(strict=False)).
    static func resolve(_ p: String) -> String {
        let expanded = (p as NSString).expandingTildeInPath
        let abs = expanded.hasPrefix("/") ? expanded : join(FileManager.default.currentDirectoryPath, expanded)
        // Path.resolve(strict=False): the longest existing prefix through realpath, the rest appended
        var head = (abs as NSString).standardizingPath
        var tail: [String] = []
        while true {
            if let r = realpath(head, nil) {
                defer { free(r) }
                return tail.isEmpty ? String(cString: r) : join([String(cString: r)] + tail.reversed())
            }
            if head == "/" || head.isEmpty {
                return (abs as NSString).standardizingPath
            }
            tail.append((head as NSString).lastPathComponent)
            head = (head as NSString).deletingLastPathComponent
        }
    }

    /// os.path.abspath: absolute and normalized, no symlink resolution.
    static func abspath(_ p: String) -> String {
        let abs = p.hasPrefix("/") ? p : join(FileManager.default.currentDirectoryPath, p)
        return (abs as NSString).standardizingPath
    }

    /// shutil.disk_usage: (total, free) from statvfs, as Python computes it.
    static func diskUsage(_ p: String) -> (total: Int64, free: Int64) {
        var s = statvfs()
        if statvfs(p, &s) != 0 {
            return (0, 0)
        }
        let total = Int64(s.f_blocks) * Int64(s.f_frsize)
        let free = Int64(s.f_bavail) * Int64(s.f_frsize)
        return (total, free)
    }

    /// os.walk(top), top-down, following no symlinked directories. Yields (dir, dirnames, filenames); the
    /// visitor returns the subset of dirnames to descend into (dirs[:] = ...).
    static func walk(_ top: String, _ visit: (String, [String], [String]) throws -> [String]) throws {
        var names: [String]
        do {
            names = try listdir(top)
        } catch {
            return
        }
        names = sortedByCodePoint(names)
        var dirs: [String] = []
        var files: [String] = []
        for n in names {
            let full = join(top, n)
            if isDir(full) {
                dirs.append(n)
            } else {
                files.append(n)
            }
        }
        let descend = try visit(top, dirs, files)
        for d in descend {
            let full = join(top, d)
            if isSymlink(full) {
                continue
            }
            try walk(full, visit)
        }
    }

    // feature: apply.sync
    /// Get everything written to the volume of `path` onto the device, its own write cache included, and wait.
    /// Only that volume: sync() flushes every mounted one, and a slow or sleeping network drive on the Mac then
    /// holds up each step of writing a card for 20 s to 2 min. sync() is left for a file system without the call.
    static func syncVolume(_ path: String) {
        if sync_volume_np(path, SYNC_VOLUME_FULLSYNC | SYNC_VOLUME_WAIT) != 0 && errno != ENOENT {
            sync()
        }
    }
}

/// A file that did not read back the bytes just written: the card (or disk) is failing.
struct ReadBackError: Error, CustomStringConvertible {
    let path: String
    let what: String
    var description: String { return "verification failed: \(path) \(what)" }
}

struct POSIXFailure: Error, CustomStringConvertible {
    let op: String
    let path: String
    let code: Int32

    var description: String {
        return "\(op) \(path): \(String(cString: strerror(code)))"
    }
}

// MARK: - JSON (Python json semantics where they matter)

enum JSON {
    static func parse(_ data: Data) throws -> Any {
        return try JSONSerialization.jsonObject(with: data, options: [.fragmentsAllowed])
    }

    static func isBool(_ v: Any?) -> Bool {
        guard let n = v as? NSNumber else { return false }
        return CFGetTypeID(n) == CFBooleanGetTypeID()
    }

    /// isinstance(v, int) and not isinstance(v, bool)
    static func isInt(_ v: Any?) -> Bool {
        guard let n = v as? NSNumber, !isBool(n) else { return false }
        return !CFNumberIsFloatType(n)
    }

    static func intValue(_ v: Any?) -> Int? {
        guard isInt(v), let n = v as? NSNumber else { return nil }
        return n.intValue
    }

    static func isNumber(_ v: Any?) -> Bool {
        guard let n = v as? NSNumber else { return false }
        return !isBool(n)
    }

    /// json.dumps(obj, indent=2, sort_keys=True) for the small values the installer writes (sources.json).
    static func dumpsPython(_ v: Any, indent: Int = 2, level: Int = 0) -> String {
        let pad = String(repeating: " ", count: indent * (level + 1))
        let padEnd = String(repeating: " ", count: indent * level)
        if v is NSNull {
            return "null"
        }
        if let s = v as? String {
            return quote(s)
        }
        if let n = v as? NSNumber {
            if isBool(n) {
                return n.boolValue ? "true" : "false"
            }
            return CFNumberIsFloatType(n) ? "\(n.doubleValue)" : "\(n.int64Value)"
        }
        if let a = v as? [Any] {
            if a.isEmpty { return "[]" }
            let items = a.map { pad + dumpsPython($0, indent: indent, level: level + 1) }
            return "[\n" + items.joined(separator: ",\n") + "\n" + padEnd + "]"
        }
        if let d = v as? [String: Any] {
            if d.isEmpty { return "{}" }
            let keys = sortedByCodePoint(Array(d.keys))
            let items = keys.map { pad + quote($0) + ": " + dumpsPython(d[$0]!, indent: indent, level: level + 1) }
            return "{\n" + items.joined(separator: ",\n") + "\n" + padEnd + "}"
        }
        return "null"
    }

    /// json.dumps string quoting with ensure_ascii=True.
    static func quote(_ s: String) -> String {
        var out = "\""
        for u in s.utf16 {
            switch u {
            case 0x22: out += "\\\""
            case 0x5C: out += "\\\\"
            case 0x0A: out += "\\n"
            case 0x0D: out += "\\r"
            case 0x09: out += "\\t"
            case 0x08: out += "\\b"
            case 0x0C: out += "\\f"
            default:
                if u < 0x20 || u > 0x7E {
                    out += String(format: "\\u%04x", u)
                } else {
                    out += String(UnicodeScalar(UInt8(u)))
                }
            }
        }
        return out + "\""
    }
}

// MARK: - Regex

func regexFirstMatch(_ pattern: String, _ text: String, options: NSRegularExpression.Options = []) -> [String?]? {
    guard let re = try? NSRegularExpression(pattern: pattern, options: options) else { return nil }
    let ns = text as NSString
    guard let m = re.firstMatch(in: text, options: [], range: NSRange(location: 0, length: ns.length)) else {
        return nil
    }
    var groups: [String?] = []
    for i in 0..<m.numberOfRanges {
        let r = m.range(at: i)
        groups.append(r.location == NSNotFound ? nil : ns.substring(with: r))
    }
    return groups
}

func regexMatches(_ pattern: String, _ text: String) -> Bool {
    return regexFirstMatch(pattern, text) != nil
}

/// Python str.split() with no argument: runs of whitespace, no empty parts.
func pySplit(_ s: String) -> [String] {
    return s.split(whereSeparator: { $0 == " " || $0 == "\t" || $0 == "\n" || $0 == "\r" || $0 == "\u{0B}" || $0 == "\u{0C}" })
        .map(String.init)
}

/// Python str.splitlines() for the line breaks that matter in text files (\n, \r\n, \r).
func pySplitLines(_ s: String) -> [String] {
    var lines: [String] = []
    var cur = ""
    var prevCR = false
    for ch in s.unicodeScalars {
        if ch == "\n" {
            if prevCR {
                prevCR = false
                continue
            }
            lines.append(cur)
            cur = ""
        } else if ch == "\r" {
            lines.append(cur)
            cur = ""
            prevCR = true
            continue
        } else {
            cur.unicodeScalars.append(ch)
        }
        prevCR = false
    }
    if !cur.isEmpty {
        lines.append(cur)
    }
    return lines
}

func hexString(_ data: Data) -> String {
    return data.map { String(format: "%02x", $0) }.joined()
}

func dataFromHex(_ hex: String) -> Data? {
    let chars = Array(hex.utf8)
    if chars.count % 2 != 0 { return nil }
    var out = Data(capacity: chars.count / 2)
    var i = 0
    while i < chars.count {
        guard let hi = hexNibble(chars[i]), let lo = hexNibble(chars[i + 1]) else { return nil }
        out.append(hi << 4 | lo)
        i += 2
    }
    return out
}

private func hexNibble(_ c: UInt8) -> UInt8? {
    switch c {
    case 0x30...0x39: return c - 0x30
    case 0x61...0x66: return c - 0x61 + 10
    case 0x41...0x46: return c - 0x41 + 10
    default: return nil
    }
}

/// Python "{:.1f}".format(x) (round-half-even on the binary value, as printf does).
func format1(_ x: Double) -> String {
    return String(format: "%.1f", x)
}
