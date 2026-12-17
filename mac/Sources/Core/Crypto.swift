// Hashes and signatures: SHA-256/512 and Ed25519 from CryptoKit (in macOS), BLAKE2b-512 and CRC-32 here
// (CryptoKit has neither). Minisign per spec 91 section 3, the same rules as g80card/minisign.py.
import CryptoKit
import Foundation

enum Hash {
    static func sha256Hex(_ data: Data) -> String {
        return hexString(Data(SHA256.hash(data: data)))
    }

    static func sha256File(_ path: String) throws -> String {
        guard let h = FileHandle(forReadingAtPath: path) else {
            throw POSIXFailure(op: "open", path: path, code: errno == 0 ? ENOENT : errno)
        }
        defer { h.closeFile() }
        var hasher = SHA256()
        while true {
            let chunk = h.readData(ofLength: 1 << 20)
            if chunk.isEmpty { break }
            hasher.update(data: chunk)
        }
        return hexString(Data(hasher.finalize()))
    }

    static func sha512(_ data: Data) -> Data {
        return Data(SHA512.hash(data: data))
    }
}

/// zlib's CRC-32 (the .ver checksums and zip entries).
enum CRC32 {
    private static let table: [UInt32] = (0..<256).map { i -> UInt32 in
        var c = UInt32(i)
        for _ in 0..<8 {
            c = (c & 1) != 0 ? (0xEDB88320 ^ (c >> 1)) : (c >> 1)
        }
        return c
    }

    static func update(_ crc: UInt32, _ data: Data) -> UInt32 {
        var c = ~crc
        data.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in
            for b in raw {
                c = table[Int((c ^ UInt32(b)) & 0xFF)] ^ (c >> 8)
            }
        }
        return ~c
    }

    static func checksum(_ data: Data) -> UInt32 {
        return update(0, data)
    }
}

/// BLAKE2b (RFC 7693), unkeyed, 64-byte digest: minisign's "ED" prehash.
enum Blake2b {
    private static let iv: [UInt64] = [
        0x6a09e667f3bcc908, 0xbb67ae8584caa73b, 0x3c6ef372fe94f82b, 0xa54ff53a5f1d36f1,
        0x510e527fade682d1, 0x9b05688c2b3e6c1f, 0x1f83d9abfb41bd6b, 0x5be0cd19137e2179,
    ]
    private static let sigma: [[Int]] = [
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15],
        [14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3],
        [11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4],
        [7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8],
        [9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13],
        [2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9],
        [12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11],
        [13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10],
        [6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5],
        [10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0],
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15],
        [14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3],
    ]

    @inline(__always) private static func rotr(_ x: UInt64, _ n: UInt64) -> UInt64 {
        return (x >> n) | (x << (64 - n))
    }

    private static func compress(_ h: inout [UInt64], _ block: [UInt8], _ t: UInt64, _ last: Bool) {
        var m = [UInt64](repeating: 0, count: 16)
        for i in 0..<16 {
            var w: UInt64 = 0
            for j in 0..<8 {
                w |= UInt64(block[i * 8 + j]) << (8 * UInt64(j))
            }
            m[i] = w
        }
        var v = h + iv
        v[12] ^= t
        // the counter's high word stays 0 (inputs < 2^64 bytes)
        if last {
            v[14] = ~v[14]
        }
        func g(_ a: Int, _ b: Int, _ c: Int, _ d: Int, _ x: UInt64, _ y: UInt64) {
            v[a] = v[a] &+ v[b] &+ x
            v[d] = rotr(v[d] ^ v[a], 32)
            v[c] = v[c] &+ v[d]
            v[b] = rotr(v[b] ^ v[c], 24)
            v[a] = v[a] &+ v[b] &+ y
            v[d] = rotr(v[d] ^ v[a], 16)
            v[c] = v[c] &+ v[d]
            v[b] = rotr(v[b] ^ v[c], 63)
        }
        for r in 0..<12 {
            let s = sigma[r]
            g(0, 4, 8, 12, m[s[0]], m[s[1]])
            g(1, 5, 9, 13, m[s[2]], m[s[3]])
            g(2, 6, 10, 14, m[s[4]], m[s[5]])
            g(3, 7, 11, 15, m[s[6]], m[s[7]])
            g(0, 5, 10, 15, m[s[8]], m[s[9]])
            g(1, 6, 11, 12, m[s[10]], m[s[11]])
            g(2, 7, 8, 13, m[s[12]], m[s[13]])
            g(3, 4, 9, 14, m[s[14]], m[s[15]])
        }
        for i in 0..<8 {
            h[i] ^= v[i] ^ v[i + 8]
        }
    }

    static func hash512(_ data: Data) -> Data {
        var h = iv
        h[0] ^= 0x01010000 ^ 64
        let bytes = [UInt8](data)
        var t: UInt64 = 0
        var off = 0
        // every full block except the final one (the final block may be full)
        while bytes.count - off > 128 {
            t += 128
            compress(&h, Array(bytes[off..<off + 128]), t, false)
            off += 128
        }
        var lastBlock = [UInt8](repeating: 0, count: 128)
        let rem = bytes.count - off
        for i in 0..<rem {
            lastBlock[i] = bytes[off + i]
        }
        t += UInt64(rem)
        compress(&h, lastBlock, t, true)
        var out = Data(capacity: 64)
        for w in h {
            for j in 0..<8 {
                out.append(UInt8((w >> (8 * UInt64(j))) & 0xFF))
            }
        }
        return out
    }
}

enum Ed25519 {
    static func verify(publicKey: Data, message: Data, signature: Data) -> Bool {
        guard publicKey.count == 32, signature.count == 64,
              let pk = try? Curve25519.Signing.PublicKey(rawRepresentation: publicKey) else {
            return false
        }
        return pk.isValidSignature(signature, for: message)
    }
}

struct MinisignError: Error, CustomStringConvertible {
    let description: String
    init(_ d: String) { description = d }
}

struct MinisignPublicKey {
    let keyId: Data
    let publicKey: Data
    let untrustedComment: String

    var keyIdHex: String { return hexString(keyId) }
}

struct MinisignSignature {
    let algorithm: Data
    let keyId: Data
    let signature: Data
    let trustedComment: String
    let globalSignature: Data
    let untrustedComment: String
}

// feature: crypto.minisign
enum Minisign {
    static let untrustedPrefix = "untrusted comment: "
    static let trustedPrefix = "trusted comment: "
    static let algRaw = Data("Ed".utf8)
    static let algPrehash = Data("ED".utf8)

    static func keyIdForPublic(_ pub: Data) -> Data {
        return Hash.sha512(pub).prefix(8)
    }

    private static func lines(_ text: String) -> [String] {
        var ls = pySplitLines(text)
        while let last = ls.last, last.isEmpty {
            ls.removeLast()
        }
        return ls
    }

    private static func b64(_ s: String, _ label: String) throws -> Data {
        // base64.b64decode(validate=True): only the alphabet and padding
        let ok = s.unicodeScalars.allSatisfy {
            ($0 >= "A" && $0 <= "Z") || ($0 >= "a" && $0 <= "z") || ($0 >= "0" && $0 <= "9") || $0 == "+" || $0 == "/" || $0 == "="
        }
        guard ok, let d = Data(base64Encoded: s) else {
            throw MinisignError("invalid base64 in \(label)")
        }
        return d
    }

    static func parsePubkey(_ text: String) throws -> MinisignPublicKey {
        let ls = lines(text)
        if ls.count != 2 {
            throw MinisignError("minisign public key must have 2 lines, got \(ls.count)")
        }
        if !ls[0].hasPrefix(untrustedPrefix) {
            throw MinisignError("minisign public key line 1 must start with 'untrusted comment: '")
        }
        let raw = try b64(ls[1].trimmingCharacters(in: .whitespaces), "public key")
        if raw.count != 42 {
            throw MinisignError("minisign public key payload must be 42 bytes, got \(raw.count)")
        }
        let r = [UInt8](raw)
        if Data(r[0..<2]) != algRaw {
            throw MinisignError("unsupported minisign public key algorithm")
        }
        return MinisignPublicKey(keyId: Data(r[2..<10]), publicKey: Data(r[10..<42]),
                                 untrustedComment: String(ls[0].dropFirst(untrustedPrefix.count)))
    }

    static func parseMinisig(_ text: String) throws -> MinisignSignature {
        let ls = lines(text)
        if ls.count != 4 {
            throw MinisignError("minisign signature must have 4 lines, got \(ls.count)")
        }
        if !ls[0].hasPrefix(untrustedPrefix) {
            throw MinisignError("minisign signature line 1 must start with 'untrusted comment: '")
        }
        if !ls[2].hasPrefix(trustedPrefix) {
            throw MinisignError("minisign signature line 3 must start with 'trusted comment: '")
        }
        let blob = [UInt8](try b64(ls[1].trimmingCharacters(in: .whitespaces), "signature"))
        if blob.count != 74 {
            throw MinisignError("minisign signature payload must be 74 bytes, got \(blob.count)")
        }
        let alg = Data(blob[0..<2])
        if alg != algRaw && alg != algPrehash {
            throw MinisignError("unsupported minisign signature algorithm")
        }
        let global = try b64(ls[3].trimmingCharacters(in: .whitespaces), "global signature")
        if global.count != 64 {
            throw MinisignError("minisign global signature must be 64 bytes, got \(global.count)")
        }
        return MinisignSignature(algorithm: alg, keyId: Data(blob[2..<10]), signature: Data(blob[10..<74]),
                                 trustedComment: String(ls[2].dropFirst(trustedPrefix.count)),
                                 globalSignature: global,
                                 untrustedComment: String(ls[0].dropFirst(untrustedPrefix.count)))
    }

    /// Verify data; returns the trusted comment. Accepts "ED" (BLAKE2b-512 prehash) and "Ed" (raw).
    @discardableResult
    static func verify(_ data: Data, minisig: String, pubkey: String) throws -> String {
        let pub = try parsePubkey(pubkey)
        let sig = try parseMinisig(minisig)
        if sig.keyId != pub.keyId {
            throw MinisignError("key id mismatch: signature has \(hexString(sig.keyId)), public key has \(pub.keyIdHex)")
        }
        let payload = sig.algorithm == algPrehash ? Blake2b.hash512(data) : data
        if !Ed25519.verify(publicKey: pub.publicKey, message: payload, signature: sig.signature) {
            throw MinisignError("invalid file signature")
        }
        let globalMsg = sig.signature + Data(sig.trustedComment.utf8)
        if !Ed25519.verify(publicKey: pub.publicKey, message: globalMsg, signature: sig.globalSignature) {
            throw MinisignError("invalid global signature (trusted comment check failed)")
        }
        return sig.trustedComment
    }
}
