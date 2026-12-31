// Texts, shared cases, crypto, index, packages and the byte-exact card vectors.
import Foundation

func loadJSON(_ path: String) -> [String: Any] {
    return ((try? JSON.parse(FS.readData(path))) as? [String: Any]) ?? [:]
}

/// 'd <path>' and 'f <path> <sha256> <x|->' lines, sorted: tools/parity.py's _manifest.
func manifest(_ root: String) -> String {
    var lines: [String] = []
    try? FS.walk(root) { dir, dirs, files in
        if dir != root {
            lines.append("d " + String(dir.dropFirst(root.count + 1)))
        }
        for f in files {
            let p = FS.join(dir, f)
            let rel = String(p.dropFirst(root.count + 1))
            let x = FS.isExecutableNoFollow(p) ? "x" : "-"
            lines.append("f \(rel) \((try? Hash.sha256File(p)) ?? "?") \(x)")
        }
        return dirs
    }
    return lines.sorted(by: { Array($0.utf8).lexicographicallyPrecedes(Array($1.utf8)) }).joined(separator: "\n") + "\n"
}

func coreTests(_ t: T, _ env: TestEnv) {
    t.section("texts (spec/texts.json, exported from texts.py)")
    let texts = loadJSON(FS.join(env.spec, "texts.json"))
    t.ok(texts.count > 100, "spec/texts.json has every string (\(texts.count))")
    t.eq(Texts.table.count, texts.count, "the app's table is that file")
    t.eq(Texts.t("insert_drive_btn", ["label": "G", "kind": "SD card", "size": "1.0 GB"]), "G (SD card, 1.0 GB)", "placeholders fill in")
    t.eq(Texts.t("card_sw_warning", ["sw": "A", "tested": "B"]),
         "Your car's software is A; this was tested on B. It will most likely work. The car checks every file before it changes anything.",
         "a long text fills in")

    t.section("drives: flush and network drives")
    let vol = NSTemporaryDirectory()
    t.eq(sync_volume_np(vol, SYNC_VOLUME_FULLSYNC | SYNC_VOLUME_WAIT), 0, "one volume can be flushed (no whole-system sync)")
    FS.syncVolume(FS.join(vol, "g80-no-such-card"))  // a pulled card: returns, no whole-system sync
    let net = Drives.networkMounts()
    t.ok(!net.contains("/"), "the startup disk is not a network drive")
    var remote = Set<String>()
    var tab: UnsafeMutablePointer<statfs>?
    let mounts = getmntinfo(&tab, MNT_NOWAIT)
    for i in 0..<Int(mounts) where tab![i].f_flags & UInt32(MNT_LOCAL) == 0 {
        remote.insert(withUnsafePointer(to: &tab![i].f_mntonname) { $0.withMemoryRebound(to: CChar.self, capacity: 1024) { String(cString: $0) } })
    }
    t.eq(net, remote, "network drives are known from the mount table (\(net.count))")

    t.section("spec/cases")
    for (file, key) in [("format_bytes.json", "cases"), ("semver.json", "valid"), ("semver.json", "compare"),
                        ("update.json", "version_from_location"), ("update.json", "is_newer"),
                        ("update_offer.json", "cases"), ("source_key.json", "cases"),
                        ("package_owners.json", "cases"), ("app_order.json", "cases"), ("card_kind.json", "cases"),
                        ("factory_block.json", "cases")] {
        let n = (loadJSON(FS.join(env.spec, "cases", file))[key] as? [Any])?.count ?? 0
        t.ok(n > 0, "spec/cases/\(file) has \(key) cases (\(n))")
    }
    for c in loadJSON(FS.join(env.spec, "cases", "app_order.json"))["cases"] as? [[String: Any]] ?? [] {
        let items = (c["items"] as? [[String]] ?? []).map { ($0[0], $0[1]) }
        let order = c["order"] as? [String] ?? []
        let expect = c["expect"] as? [String] ?? []
        t.eq(sortAppOrder(items, order), expect, "app order: \(c["name"]!)")
    }
    for (i, c) in (loadJSON(FS.join(env.spec, "cases", "card_kind.json"))["cases"] as? [[String: Any]] ?? []).enumerated() {
        let card = env.scratch("card_kind_\(i)")
        for rel in c["files"] as! [String] {
            let p = FS.join(card, rel)
            try! FileManager.default.createDirectory(atPath: (p as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
            try! Data("x".utf8).write(to: URL(fileURLWithPath: p))
        }
        let got = try! Recognize.inspect(card), want = c["expect"] as! [String: String]
        t.eq([got.kind, got.medium], [want["kind"]!, want["medium"]!], "what this card is: \(c["name"]!)")
    }
    for c in loadJSON(FS.join(env.spec, "cases", "factory_block.json"))["cases"] as? [[String: Any]] ?? [] {
        let d = Data((c["in"] as! String).utf8)
        t.eq(try? Factory.blockedManifest(d), Data((c["expect"] as! String).utf8), "blocked manifest: \(c["name"]!)")
        t.eq(Factory.isBlockedManifest(d), c["blocked_before"] as! Bool, "is it blocked: \(c["name"]!)")
    }
    for c in loadJSON(FS.join(env.spec, "cases", "format_bytes.json"))["cases"] as? [[String: Any]] ?? [] {
        let n = (c["in"] as! NSNumber).int64Value
        t.eq(formatBytes(n), c["expect"] as! String, "format_bytes(\(n))")
    }
    let sem = loadJSON(FS.join(env.spec, "cases", "semver.json"))
    for c in sem["valid"] as? [[String: Any]] ?? [] {
        t.eq(Semver.isValid(c["in"]), c["valid"] as! Bool, "is_valid_semver('\(c["in"]!)')")
    }
    for c in sem["compare"] as? [[String: Any]] ?? [] {
        let a = try! Semver.parse(c["a"] as! String), b = try! Semver.parse(c["b"] as! String)
        t.eq(a < b ? -1 : (a > b ? 1 : 0), (c["expect"] as! NSNumber).intValue, "compare \(c["a"]!) \(c["b"]!)")
    }
    let upd = loadJSON(FS.join(env.spec, "cases", "update.json"))
    for c in upd["version_from_location"] as? [[String: Any]] ?? [] {
        t.eq(Updater.versionFromLocation(c["in"] as? String), c["expect"] as? String, "update: \(c["name"]!)")
    }
    for c in upd["is_newer"] as? [[String: Any]] ?? [] {
        t.eq(Updater.isNewer(c["remote"] as! String, than: c["local"] as! String), c["expect"] as! Bool, "update: \(c["name"]!)")
    }

    // the update offer, from the reference's update_lines
    for c in loadJSON(FS.join(env.spec, "cases", "update_offer.json"))["cases"] as? [[String: Any]] ?? [] {
        var report: CarReport?
        if let st = c["car_status"] as? String {
            report = CarReport(folder: "g80probe/x", resultCode: nil, resultText: nil, shellVersion: nil,
                               launcherVersion: c["car_launcher"] as? String, status: st)
        }
        let apps = c["apps"] as? [[String: Any]] ?? []
        var versions: [String: String] = [:]
        for a in apps { if let i = a["installed"] as? String { versions[a["id"] as! String] = i } }
        let info = CardInfo(mount: "/card", kind: "map_card", medium: "sd", cardSwVersion: nil,
                            cardState: c["card_state"] as! String, action: c["action"] as! String,
                            apps: apps.map { $0["id"] as! String }.sorted(), g80cpOff: false, armedShellVersion: nil,
                            armedLauncherVersion: c["armed_launcher"] as? String, carReport: report, freeBytes: 0,
                            totalBytes: 0, problems: [], appVersions: versions)
        let opts = apps.map {
            AppOption(id: $0["id"] as! String, name: $0["name"] as! String, version: $0["offered"] as! String,
                      sizeBytes: 0, description: "", entry: [:], allowed: $0["allowed"] as! Bool, reason: nil,
                      selectedByDefault: false, installedVersion: $0["installed"] as? String)
        }
        let core: Meta? = (c["core"] as? String).map { ["id": "g80.core", "version": $0] }
        t.eq(updateLines(info, core, opts), c["expect"] as? [String] ?? [], "update offer: \(c["name"]!)")
    }

    let sk = loadJSON(FS.join(env.spec, "cases", "source_key.json"))
    t.eq(Sources.defaultURL, sk["default"] as? String ?? "", "the default source address, spelled as the reference spells it")
    let skc = sk["cases"] as? [[String: Any]] ?? []
    for c in skc {
        let a = c["in"] as! String
        let first = skc[(c["same_as"] as! NSNumber).intValue]["in"] as! String
        t.eq(Sources.key(a) == Sources.key(first), true, "same source as \(first): \(a)")
        t.eq(Sources.isDefault(a), c["is_default"] as! Bool, "is the default source: \(a)")
    }
    // and the ones that are not the same
    for (i, c) in skc.enumerated() where (c["same_as"] as! NSNumber).intValue == i {
        for (k, d) in skc.enumerated() where k < i && (d["same_as"] as! NSNumber).intValue == k {
            t.ok(Sources.key(c["in"] as! String) != Sources.key(d["in"] as! String), "different sources: \(c["in"]!) / \(d["in"]!)")
        }
    }

    t.section("BLAKE2b-512 (RFC 7693), Ed25519 (RFC 8032), CRC-32")
    t.eq(hexString(Blake2b.hash512(Data())),
         "786a02f742015903c6c6fd852552d272912f4740e15847618a86e217f71f5419d25e1031afee585313896444934eb04b903a685b1448b755d56f701afe9be2ce", "empty input")
    t.eq(hexString(Blake2b.hash512(Data("abc".utf8))),
         "ba80a53f981c4d0d6a2797b69f12f6e94c212f14685ac4b74b12bb6fdbffa2d17d87c5392aab792dc252d5de4533cc9518d38aa8dbf1925ab92386edd4009923", "\"abc\"")
    let block = Data((0..<128).map { UInt8($0) })
    t.ok(Blake2b.hash512(block) != Blake2b.hash512(block + Data([0])), "exactly one block differs from one block + 1 byte")
    let pub2 = dataFromHex("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c")!
    let sig2 = dataFromHex("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00")!
    t.ok(Ed25519.verify(publicKey: pub2, message: Data([0x72]), signature: sig2), "RFC 8032 test 2 verifies")
    t.ok(!Ed25519.verify(publicKey: pub2, message: Data([0x73]), signature: sig2), "a changed message fails")
    t.ok(!Ed25519.verify(publicKey: pub2, message: Data([0x72]), signature: Data(count: 63)), "a short signature fails")
    t.eq(CRC32.checksum(Data("123456789".utf8)), 0xCBF43926, "CRC-32 check value")

    t.section("minisign + index (g80-platform tests/vectors/index)")
    if let plat = env.platform {
        let dir = FS.join(plat, "tests", "vectors", "index")
        for (name, sigOK, parseOK) in [("good", true, true), ("good_ed", true, true), ("unknown_field", true, true),
                                       ("bad_entry", true, false), ("format2", true, false),
                                       ("bad_sig", false, false), ("wrong_key", false, false)] {
            let d = FS.join(dir, name)
            let idx = try! FS.readData(FS.join(d, "index.json"))
            let sig = try! FS.readTextReplacing(FS.join(d, "index.json.minisig"))
            let pub = try! FS.readTextReplacing(FS.join(d, "key.pub"))
            var sigErr: Error?
            do { try Minisign.verify(idx, minisig: sig, pubkey: pub) } catch { sigErr = error }
            t.eq(sigErr == nil, sigOK, "\(name): signature")
            if sigOK {
                var perr: Error?
                do { _ = try SourceIndex.parse(idx) } catch { perr = error }
                t.eq(perr == nil, parseOK, "\(name): index rules\(perr.map { " (\($0))" } ?? "")")
                if name == "format2" {
                    t.ok("\(perr!)".contains("newer installer"), "format 2 asks for a newer installer")
                }
            }
        }
    } else {
        t.skip("no g80-platform checkout (set G80_PLATFORM)")
    }

    t.section("the list of third-party sources (g80-platform tests/vectors/community)")
    if let plat = env.platform {
        for (name, count) in [("good", 2), ("empty", 0), ("unknown_field", 2), ("bad_sig", -1), ("bad_url", -1),
                              ("bad_key", -1), ("listed_twice", -1), ("format2", -1)] {
            let d = FS.join(plat, "tests", "vectors", "community", name)
            var got = -1
            var why = ""
            do {
                got = try SourceList.verifyAndParse(FS.readData(FS.join(d, "community.json")),
                                                    minisig: FS.readTextReplacing(FS.join(d, "community.json.minisig")),
                                                    pubkey: FS.readTextReplacing(FS.join(d, "key.pub"))).count
            } catch {
                why = "\(error)"
            }
            t.eq(got, count, "\(name): \(count < 0 ? "refused (\(why))" : "\(count) sources")")
        }
    } else {
        t.skip("no g80-platform checkout (set G80_PLATFORM)")
    }
    for c in loadJSON(FS.join(env.spec, "cases", "package_owners.json"))["cases"] as? [[String: Any]] ?? [] {
        let want = (c["expect"] as! [String: Any]).mapValues { ($0 as! NSNumber).intValue }
        t.eq(Sources.packageOwners(c["indexes"] as! [Meta]), want, "which source a package comes from: \(c["name"]!)")
    }

    t.section("the signed TEST source (spec/vectors/source)")
    let src = FS.join(env.spec, "vectors", "source")
    let cfg = env.scratch("cfg_core")
    do {
        let (idx, dir) = try Sources.fetchLocalFolder(src, configDir: cfg)
        let pkgs = idx["packages"] as! [Meta]
        t.eq(pkgs.count, 3, "verified, three packages")
        for p in pkgs {
            let path = try Download.get(p, cacheDir: FS.join(cfg, "cache"), localDir: dir)
            t.ok(FS.isFile(path), "\(p["id"]!) \(p["version"]!): copied into the cache, size, sha256 and package rules hold")
        }
    } catch {
        t.ok(false, "local source verifies", "\(error)")
    }
    let tampered = env.scratch("tampered_source")
    copyTree(src, tampered)
    var idx = try! FS.readData(FS.join(tampered, "index.json"))
    idx[idx.count - 3] ^= 0x01
    try? FS.writePlain(FS.join(tampered, "index.json"), idx)
    t.throwsError("a changed index.json is refused", contains: "verification failed") {
        _ = try Sources.fetchLocalFolder(tampered, configDir: cfg)
    }

    t.section("zip + packages")
    let w = ZipWriter()
    w.add("payload/a.txt", Data("hello hello hello hello".utf8))
    w.add("payload/empty", Data())
    w.add("package.json", Data("{}".utf8), mode: 0o100755)
    let zr = try? ZipReader(data: w.finish())
    t.eq(zr?.entries.count ?? 0, 3, "zip round trip: three entries")
    t.eq((try? zr?.read("payload/a.txt")).flatMap { $0 }.map { String(decoding: $0, as: UTF8.self) } ?? "", "hello hello hello hello", "deflated entry reads back")
    t.eq((try? zr?.read("payload/empty"))??.count ?? -1, 0, "empty entry reads back")
    t.eq(zr?.entry("package.json")?.unixMode ?? 0, 0o100755, "unix mode kept")
    let q20 = FS.join(src, "q20-1.1.0.g80pkg")
    let meta = try? Package.read(q20)
    t.eq(meta?["id"] as? String, "q20", "a reference-made package reads")
    // pack_app of the extracted app gives the same payload
    let ex = env.scratch("extract_q20")
    try? Card.extractAppPkg(q20, FS.join(ex, "q20"))
    let repacked = FS.join(ex, "q20.g80pkg")
    do {
        let m2 = try Package.packApp(FS.join(ex, "q20"), repacked)
        t.eq(NSDictionary(dictionary: m2["files"] as! [String: Any]), NSDictionary(dictionary: meta?["files"] as? [String: Any] ?? [:]), "pack_app of the extracted app: the same payload hashes")
        t.eq(m2["version"] as? String, "1.0.0", "pack_app reads app.json's version 1 as 1.0.0 (as the reference)")
    } catch {
        t.ok(false, "pack_app", "\(error)")
    }
    let bad = env.scratch("bad_pkg")
    let bw = ZipWriter()
    bw.add("../evil", Data("x".utf8))
    try? FS.writePlain(FS.join(bad, "bad.g80pkg"), bw.finish())
    t.throwsError("a '..' entry is refused", contains: "'..'") { _ = try Package.read(FS.join(bad, "bad.g80pkg")) }

    t.section(".ver and .lge.upgrade.xml")
    let (x, old, new) = try! Card.bumpUpgradeVersionText("<a>\r\n<version>DH.USA.SOP.10.099</version>\r\n<versionCountry>DH.USA.SOP.10.099</versionCountry>\r\n")
    t.eq(old, "DH.USA.SOP.10.099", "old version")
    t.eq(new, "DH.USA.SOP.10.100", "bumped, width kept")
    t.ok(x.contains("<versionCountry>DH.USA.SOP.10.100</versionCountry>\r\n"), "versionCountry follows, CRLF kept")
    t.eq(Card.bumpVerStr("X.009"), "X.010", "zero padding kept")
    let vd = env.scratch("ver")
    let ver = FS.join(vd, "x.ver")
    try? FS.writePlain(ver, Data("d|.lge.upgrade.xml|1|111|222|1\r\nd|AppUpgrade|2|333|444|1\nlast|no|end".utf8))
    try? FS.writePlain(FS.join(vd, "AppUpgrade"), Data("123456789".utf8))
    try? Card.patchVerFile(ver, target: "AppUpgrade", replacement: FS.join(vd, "AppUpgrade"))
    t.eq(String(decoding: (try? FS.readData(ver)) ?? Data(), as: UTF8.self),
         "d|.lge.upgrade.xml|1|111|222|1\r\nd|AppUpgrade|2|-873187034|9|1\nlast|no|end", "signed CRC and size patched, every line end kept")
}

func cardVectorTests(_ t: T, _ env: TestEnv) {
    t.section("card layouts, byte for byte against g80card (spec/vectors/card)")
    let base = FS.join(env.spec, "vectors", "card")
    let doc = loadJSON(FS.join(base, "cases.json"))
    t.ok(((doc["cases"] as? [Any])?.count ?? 0) >= 14, "spec/vectors/card/cases.json lists the cases")
    let stamp = doc["stamp"] as? String ?? ""
    let src = FS.join(env.spec, "vectors", "source")
    for c in doc["cases"] as? [[String: Any]] ?? [] {
        let name = c["name"] as! String
        let work = env.scratch("card_\(name)")
        let card = FS.join(work, "card")
        copyTree(FS.join(base, name, "before"), card)
        let beforeWant = (try? FS.readTextReplacing(FS.join(base, name, "before.txt"))) ?? ""
        let gotBefore = manifest(card)
        t.ok(gotBefore == beforeWant, "\(name): before/ is the exported card", "\(gotBefore)")
        var err: String?
        do {
            try Card.install(card, corePkg: (c["core"] as? String).map { FS.join(src, $0) }, arm: c["arm"] as? String,
                             appPkgs: (c["apps"] as? [String] ?? []).map { FS.join(src, $0) }, stampOverride: stamp)
        } catch {
            err = "\(error)".replacingOccurrences(of: card, with: "<card>")
        }
        t.eq(err ?? "none", (c["error"] as? String) ?? "none", "\(name): outcome")
        let want = (try? FS.readTextReplacing(FS.join(base, name, "after.txt"))) ?? ""
        let got = manifest(card)
        if got != want {
            let gl = Set(got.split(separator: "\n")), wl = Set(want.split(separator: "\n"))
            let diff = (gl.subtracting(wl).map { "+ \($0)" } + wl.subtracting(gl).map { "- \($0)" }).sorted().prefix(8)
            t.ok(false, "\(name): every file and folder as g80card leaves it", diff.joined(separator: "\n      "))
        } else {
            t.ok(true, "\(name): every file and folder as g80card leaves it")
        }
    }
}

// feature: card.copy_first
func copyFirstTests(_ t: T, _ env: TestEnv) {
    t.section("copy first: nothing moved or deleted before its copy reads back the same")
    let b = FS.join(env.spec, "vectors", "card")
    let src = FS.join(env.spec, "vectors", "source")
    let stamp = loadJSON(FS.join(b, "cases.json"))["stamp"] as? String ?? ""
    let d = env.scratch("copy_first")

    let f = FS.join(d, "a.bin")
    try? FS.writePlain(f, Data("old".utf8))
    try? FS.writePlain(f, Data("new contents".utf8))
    t.eq(String(decoding: (try? FS.readData(f)) ?? Data(), as: UTF8.self), "new contents", "a write replaces the file whole")
    t.eq(((try? FS.listdir(d)) ?? []).count, 1, "and leaves no temp file beside it")
    let to = FS.join(d, "sub", "b.bin")
    try? FS.moveVerified(f, to)
    t.ok(!FS.exists(f) && String(decoding: (try? FS.readData(to)) ?? Data(), as: UTF8.self) == "new contents",
         "a move is a checked copy, then the original goes")

    // a run cut off between the two renames of the g80apps/ swap: the old folder is the only copy left
    var card = FS.join(d, "cut_swap")
    copyTree(FS.join(b, "map_apps_only", "before"), card)
    try? FS.rename(FS.join(card, "g80apps"), FS.join(card, "g80apps.old"))
    var said: [String] = []
    do {
        try Card.install(card, appPkgs: [FS.join(src, "carplay-1.2.0.g80pkg")], stampOverride: stamp, say: { said.append($0) })
    } catch {
        t.ok(false, "install after a cut swap", "\(error)")
    }
    t.eq(manifest(card), (try? FS.readTextReplacing(FS.join(b, "map_apps_only", "after.txt"))) ?? "",
         "g80apps.old is put back, not deleted: the card ends as if the run had never been cut")
    t.ok(said.contains { $0.contains("put back from g80apps.old") }, "and says so")

    // a disarmed card whose old stash holds a file that is not at the card root: refused, card unchanged
    card = FS.join(d, "lone_stash")
    copyTree(FS.join(b, "map_first_arm", "before"), card)
    try? FS.writePlain(FS.join(card, "g80apps", ".installer", "STATE"), Data("state disarmed\naction install\n".utf8))
    try? FS.writePlain(FS.join(card, "g80apps", ".installer", "stash", "AppUpgrade"), Data("the only copy of something".utf8))
    let before = manifest(card)
    var err = ""
    do {
        try Card.install(card, corePkg: FS.join(src, "g80.core-1.5.0.g80pkg"), arm: "install", appPkgs: [], stampOverride: stamp)
    } catch {
        err = "\(error)"
    }
    t.ok(err.contains("stash/AppUpgrade is not at the card root"), "an old stash that is not at the root is never deleted: refused", err)
    t.eq(manifest(card), before, "and the card is unchanged")
}
