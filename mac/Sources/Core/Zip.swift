// A small zip reader and writer for .g80pkg packages and support reports. Inflate/deflate come from
// Apple's Compression framework (COMPRESSION_ZLIB is raw DEFLATE, the zip method 8 stream).
import Compression
import Foundation

struct ZipError: Error, CustomStringConvertible {
    let description: String
    init(_ d: String) { description = d }
}

struct ZipEntryInfo {
    let filename: String
    let method: UInt16
    let flags: UInt16
    let crc: UInt32
    let compressedSize: Int
    let uncompressedSize: Int
    let localHeaderOffset: Int
    let externalAttr: UInt32
    let createSystem: UInt8

    /// ZipInfo.is_dir()
    var isDir: Bool { return filename.hasSuffix("/") }
    var unixMode: UInt32 { return externalAttr >> 16 }
}

final class ZipReader {
    let data: Data
    private(set) var entries: [ZipEntryInfo] = []

    init(path: String) throws {
        do {
            data = try FS.readData(path)
        } catch {
            throw ZipError("cannot open zip \(path): \(error)")
        }
        try parseCentralDirectory()
    }

    init(data: Data) throws {
        self.data = data
        try parseCentralDirectory()
    }

    private func u16(_ o: Int) -> UInt16 {
        return UInt16(data[data.startIndex + o]) | UInt16(data[data.startIndex + o + 1]) << 8
    }

    private func u32(_ o: Int) -> UInt32 {
        var v: UInt32 = 0
        for i in 0..<4 {
            v |= UInt32(data[data.startIndex + o + i]) << (8 * UInt32(i))
        }
        return v
    }

    private func parseCentralDirectory() throws {
        let n = data.count
        if n < 22 {
            throw ZipError("File is not a zip file")
        }
        var eocd = -1
        let lowest = max(0, n - 22 - 65535)
        var i = n - 22
        while i >= lowest {
            if u32(i) == 0x06054b50 {
                eocd = i
                break
            }
            i -= 1
        }
        if eocd < 0 {
            throw ZipError("File is not a zip file")
        }
        let count = Int(u16(eocd + 10))
        let cdSize = Int(u32(eocd + 12))
        let cdOffset = Int(u32(eocd + 16))
        if count == 0xFFFF || cdOffset == 0xFFFFFFFF {
            throw ZipError("zip64 archives are not supported")
        }
        // Python's zipfile tolerates bytes prepended before the archive ("concat"); so do we.
        let concat = eocd - cdSize - cdOffset
        if concat < 0 {
            throw ZipError("Bad offset for central directory")
        }
        var p = cdOffset + concat
        var out: [ZipEntryInfo] = []
        for _ in 0..<count {
            if p + 46 > n || u32(p) != 0x02014b50 {
                throw ZipError("Bad magic number for central directory")
            }
            let createSystem = UInt8(u16(p + 4) >> 8)
            let flags = u16(p + 8)
            let method = u16(p + 10)
            let crc = u32(p + 16)
            let csize = Int(u32(p + 20))
            let usize = Int(u32(p + 24))
            let nameLen = Int(u16(p + 28))
            let extraLen = Int(u16(p + 30))
            let commentLen = Int(u16(p + 32))
            let ext = u32(p + 38)
            let lho = Int(u32(p + 42))
            if p + 46 + nameLen > n {
                throw ZipError("truncated central directory")
            }
            let nameBytes = data.subdata(in: (data.startIndex + p + 46)..<(data.startIndex + p + 46 + nameLen))
            let name: String
            if flags & 0x800 != 0 {
                guard let s = String(data: nameBytes, encoding: .utf8) else {
                    throw ZipError("invalid UTF-8 entry name")
                }
                name = s
            } else {
                // cp437: ASCII stays ASCII; anything else becomes non-ASCII and is refused by the package rules
                name = String(nameBytes.map { Character(UnicodeScalar($0 < 0x80 ? $0 : 0xC0 | ($0 & 0x3F))) })
            }
            out.append(ZipEntryInfo(filename: name, method: method, flags: flags, crc: crc, compressedSize: csize,
                                    uncompressedSize: usize, localHeaderOffset: lho + concat, externalAttr: ext,
                                    createSystem: createSystem))
            p += 46 + nameLen + extraLen + commentLen
        }
        entries = out
    }

    func entry(_ name: String) -> ZipEntryInfo? {
        return entries.first { $0.filename == name }
    }

    func read(_ name: String) throws -> Data {
        guard let e = entry(name) else {
            throw ZipError("There is no item named '\(name)' in the archive")
        }
        return try read(e)
    }

    func read(_ e: ZipEntryInfo) throws -> Data {
        if e.flags & 0x1 != 0 {
            throw ZipError("\(e.filename) is encrypted")
        }
        let lh = e.localHeaderOffset
        if lh + 30 > data.count || u32(lh) != 0x04034b50 {
            throw ZipError("Bad magic number for file header")
        }
        let nameLen = Int(u16(lh + 26))
        let extraLen = Int(u16(lh + 28))
        let start = lh + 30 + nameLen + extraLen
        if start + e.compressedSize > data.count {
            throw ZipError("truncated entry \(e.filename)")
        }
        let comp = data.subdata(in: (data.startIndex + start)..<(data.startIndex + start + e.compressedSize))
        let out: Data
        switch e.method {
        case 0:
            out = comp
        case 8:
            out = try Deflate.inflate(comp, expectedSize: e.uncompressedSize)
        default:
            throw ZipError("compression method \(e.method) is not supported")
        }
        if out.count != e.uncompressedSize {
            throw ZipError("Bad size for file \(e.filename)")
        }
        if CRC32.checksum(out) != e.crc {
            throw ZipError("Bad CRC-32 for file \(e.filename)")
        }
        return out
    }
}

enum Deflate {
    static func inflate(_ src: Data, expectedSize: Int) throws -> Data {
        if expectedSize == 0 {
            return Data()
        }
        // one spare byte: a stream that inflates to more than the header says is caught by the size check
        let cap = expectedSize + 1
        var dst = Data(count: cap)
        let n = dst.withUnsafeMutableBytes { (d: UnsafeMutableRawBufferPointer) -> Int in
            src.withUnsafeBytes { (s: UnsafeRawBufferPointer) -> Int in
                guard let db = d.bindMemory(to: UInt8.self).baseAddress,
                      let sb = s.bindMemory(to: UInt8.self).baseAddress else { return 0 }
                return compression_decode_buffer(db, cap, sb, src.count, nil, COMPRESSION_ZLIB)
            }
        }
        if n == 0 {
            throw ZipError("Error -3 while decompressing data")
        }
        return dst.prefix(n)
    }

    static func deflate(_ src: Data) -> Data? {
        if src.isEmpty {
            return Data([0x03, 0x00])
        }
        let cap = src.count + src.count / 10 + 1024
        var dst = Data(count: cap)
        let n = dst.withUnsafeMutableBytes { (d: UnsafeMutableRawBufferPointer) -> Int in
            src.withUnsafeBytes { (s: UnsafeRawBufferPointer) -> Int in
                guard let db = d.bindMemory(to: UInt8.self).baseAddress,
                      let sb = s.bindMemory(to: UInt8.self).baseAddress else { return 0 }
                return compression_encode_buffer(db, cap, sb, src.count, nil, COMPRESSION_ZLIB)
            }
        }
        return n == 0 ? nil : dst.prefix(n)
    }
}

/// Writes a zip the way g80card.write_reproducible_zip does: sorted, 1980-01-01, unix modes, deflate.
final class ZipWriter {
    private var body = Data()
    private var central = Data()
    private var count = 0

    private static func le16(_ v: UInt16) -> Data {
        return Data([UInt8(v & 0xFF), UInt8(v >> 8)])
    }

    private static func le32(_ v: UInt32) -> Data {
        return Data([UInt8(v & 0xFF), UInt8((v >> 8) & 0xFF), UInt8((v >> 16) & 0xFF), UInt8(v >> 24)])
    }

    /// dosTime/dosDate default to 1980-01-01 00:00:00.
    func add(_ name: String, _ data: Data, mode: UInt32 = 0o100644, dosTime: UInt16 = 0, dosDate: UInt16 = 0x21) {
        let nameData = Data(name.utf8)
        let crc = CRC32.checksum(data)
        var method: UInt16 = 0
        var payload = data
        if let z = Deflate.deflate(data) {
            method = 8
            payload = z
        }
        let flags: UInt16 = nameData.allSatisfy({ $0 < 0x80 }) ? 0 : 0x800
        let offset = UInt32(body.count)
        var lh = Data()
        lh += ZipWriter.le32(0x04034b50)
        lh += ZipWriter.le16(20)
        lh += ZipWriter.le16(flags)
        lh += ZipWriter.le16(method)
        lh += ZipWriter.le16(dosTime)
        lh += ZipWriter.le16(dosDate)
        lh += ZipWriter.le32(crc)
        lh += ZipWriter.le32(UInt32(payload.count))
        lh += ZipWriter.le32(UInt32(data.count))
        lh += ZipWriter.le16(UInt16(nameData.count))
        lh += ZipWriter.le16(0)
        lh += nameData
        body += lh
        body += payload

        var cd = Data()
        cd += ZipWriter.le32(0x02014b50)
        cd += ZipWriter.le16(0x0314)  // made by: unix (3), 2.0
        cd += ZipWriter.le16(20)
        cd += ZipWriter.le16(flags)
        cd += ZipWriter.le16(method)
        cd += ZipWriter.le16(dosTime)
        cd += ZipWriter.le16(dosDate)
        cd += ZipWriter.le32(crc)
        cd += ZipWriter.le32(UInt32(payload.count))
        cd += ZipWriter.le32(UInt32(data.count))
        cd += ZipWriter.le16(UInt16(nameData.count))
        cd += ZipWriter.le16(0)
        cd += ZipWriter.le16(0)
        cd += ZipWriter.le16(0)
        cd += ZipWriter.le16(0)
        cd += ZipWriter.le32((mode & 0xFFFF) << 16)
        cd += ZipWriter.le32(offset)
        cd += nameData
        central += cd
        count += 1
    }

    func finish() -> Data {
        var out = body
        let cdOffset = UInt32(out.count)
        out += central
        out += ZipWriter.le32(0x06054b50)
        out += ZipWriter.le16(0)
        out += ZipWriter.le16(0)
        out += ZipWriter.le16(UInt16(count))
        out += ZipWriter.le16(UInt16(count))
        out += ZipWriter.le32(UInt32(central.count))
        out += ZipWriter.le32(cdOffset)
        out += ZipWriter.le16(0)
        return out
    }

    static func dosStamp(_ date: Date) -> (time: UInt16, date: UInt16) {
        let c = Calendar(identifier: .gregorian).dateComponents([.year, .month, .day, .hour, .minute, .second], from: date)
        let y: Int = max(1980, c.year ?? 1980)
        let mo: Int = c.month ?? 1
        let dd: Int = c.day ?? 1
        let hh: Int = c.hour ?? 0
        let mi: Int = c.minute ?? 0
        let ss: Int = c.second ?? 0
        let dv: Int = ((y - 1980) << 9) | (mo << 5) | dd
        let tv: Int = (hh << 11) | (mi << 5) | (ss / 2)
        let d = UInt16(truncatingIfNeeded: dv)
        let t = UInt16(truncatingIfNeeded: tv)
        return (t, d)
    }
}
