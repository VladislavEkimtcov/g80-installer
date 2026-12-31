// Apply a plan to a card, clean "._*" files, sync, re-read and verify every written file: apply.py.
import Foundation

struct ApplyError: Error, CustomStringConvertible {
    let description: String
    init(_ d: String) { description = d }
}

struct ApplyReport {
    let mount: String
    let armAction: String?
    let apps: [String]
    let verifiedFiles: Int
    let verifiedBytes: Int64
    let removedDotFiles: Int
    let state: CardState
}

/// installer.log with the reference's rotation (256 KB, 3 backups) and line format.
enum InstallerLog {
    static let maxBytes: Int64 = 256 * 1024
    static let backups = 3
    private static let lock = NSLock()

    static func path(_ configDir: String) -> String {
        return FS.join(configDir, "installer.log")
    }

    static func write(_ message: String, configDir: String) {
        lock.lock()
        defer { lock.unlock() }
        let p = path(configDir)
        try? FS.mkdirs(configDir)
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyy-MM-dd HH:mm:ss,SSS"
        let line = "\(f.string(from: Date())) INFO \(message)\n"
        let data = Data(line.utf8)
        if FS.isFile(p) && FS.size(p) + Int64(data.count) > maxBytes {
            for i in stride(from: backups - 1, through: 1, by: -1) {
                let src = "\(p).\(i)"
                if FS.exists(src) {
                    try? FS.remove("\(p).\(i + 1)")
                    try? FS.rename(src, "\(p).\(i + 1)")
                }
            }
            try? FS.remove("\(p).1")
            try? FS.rename(p, "\(p).1")
        }
        if !FS.exists(p) {
            FileManager.default.createFile(atPath: p, contents: nil, attributes: nil)
        }
        if let h = FileHandle(forWritingAtPath: p) {
            h.seekToEndOfFile()
            h.write(data)
            h.closeFile()
        }
    }
}

// feature: apply.verify, apply.clean_dot_files
enum Applier {
    typealias Progress = (String, Int, Int) -> Void

    static func cleanDotUnderscore(_ root: String) -> Int {
        var removed = 0
        if FS.isDir(root) {
            for e in (try? FS.listdir(root)) ?? [] where e.hasPrefix("._") {
                let p = FS.join(root, e)
                if FS.isFile(p) || FS.isSymlink(p) {
                    if unlink(p) == 0 { removed += 1 }
                }
            }
        }
        let g = FS.join(root, "g80apps")
        if FS.isDir(g) {
            try? FS.walk(g) { dir, dirs, files in
                for f in files where f.hasPrefix("._") {
                    let p = FS.join(dir, f)
                    if FS.isFile(p) || FS.isSymlink(p) {
                        if unlink(p) == 0 { removed += 1 }
                    }
                }
                return dirs
            }
        }
        return removed
    }

    /// Each app package's own package.json at g80apps/<id>/.package.json: what version is on the card. The
    /// launcher reads only app.json and pack_app leaves dot files out. Returns (path, sha256) to verify.
    static func writeInstalledRecords(_ root: String, _ appPkgs: [String]) throws -> [(String, String)] {
        var out: [(String, String)] = []
        for ap in appPkgs {
            let data = try ZipReader(path: ap).read("package.json")
            guard let m = (try? JSON.parse(data)) as? Meta, let id = m["id"] as? String else {
                throw ApplyError("no package.json id in \(ap)")
            }
            let dst = FS.join(root, "g80apps", id, Recognize.installedRecord)
            try FS.writePlain(dst, data, mode: 0o644)
            out.append((dst, Hash.sha256Hex(data)))
        }
        return out
    }

    // feature: card.app_order
    /// Write the preferred launcher tile order to g80apps/.order.json (copy-first). Returns (path, sha256) to verify.
    static func writeAppOrder(_ root: String, _ order: [String]) throws -> [(String, String)] {
        let ids = order.filter { !$0.isEmpty }
        if ids.isEmpty { return [] }
        let data = Data((JSON.dumpsPython(["order": ids]) + "\n").utf8)
        let dst = FS.join(root, "g80apps", Recognize.orderFile)
        try FS.writePlain(dst, data, mode: 0o644)
        return [(dst, Hash.sha256Hex(data))]
    }

    static func expectedCoreTargets(_ coreMeta: Meta, _ arm: String) -> [(String, String)] {
        let files = coreMeta["files"] as? [String: Any] ?? [:]
        var out: [(String, String)] = []
        for arc in sortedByCodePoint(Array(files.keys)) {
            let sha = files[arc] as! String
            if arc == "payload/AppUpgrade" {
                out.append(("AppUpgrade", sha))
            } else if arc.hasPrefix("payload/installer/") {
                let rel = String(arc.dropFirst("payload/installer/".count))
                if rel == "manifest.\(arm)" {
                    out.append(("g80apps/.installer/manifest", sha))
                } else if rel.hasPrefix("manifest.") {
                    continue
                } else if rel.hasPrefix("guide/") || rel.hasPrefix("tools/") {
                    out.append(("g80apps/.installer/" + rel, sha))
                } else if rel.hasPrefix("payload/") {
                    if arm != "stock" { out.append(("g80apps/.installer/" + rel, sha)) }
                } else if rel.hasPrefix("tree/") || rel == "launcher.list" {
                    if arm == "install" { out.append(("g80apps/.installer/" + rel, sha)) }
                }
            }
        }
        return out
    }

    static func verifyWritten(_ root: String, appPkgs: [String], corePath: String?, arm: String?,
                              extra: [(String, String)], progress: Progress?) throws -> (Int, Int64) {
        var checks: [(String, String)] = []
        for ap in appPkgs {
            let meta = try Package.read(ap)
            let id = meta["id"] as! String
            let files = meta["files"] as! [String: Any]
            for arc in sortedByCodePoint(Array(files.keys)) {
                checks.append((FS.join(root, "g80apps", id, String(arc.dropFirst("payload/".count))), files[arc] as! String))
            }
        }
        if let a = arm, let cp = corePath {
            let cm = try Package.read(cp)
            for (rel, sha) in expectedCoreTargets(cm, a) {
                checks.append((FS.join(root, rel), sha))
            }
            for (fname, sha) in Card.parseStateFile(FS.join(root, "g80apps", ".installer", "STATE")).root {
                checks.append((FS.join(root, fname), sha))
            }
        }
        checks += extra
        var bytes: Int64 = 0
        for (idx, (p, sha)) in checks.enumerated() {
            if !FS.isFile(p) {
                throw ApplyError("verification failed: missing written file \(p)")
            }
            let actual = try Hash.sha256File(p)
            if actual != sha {
                throw ApplyError("verification failed for \(p): expected sha256 \(sha), got \(actual)")
            }
            bytes += FS.size(p)
            progress?("verify", idx + 1, checks.count)
        }
        return (checks.count, bytes)
    }

    static func copyDirPlainWithHashes(_ src: String, _ dst: String) throws -> [(String, String)] {
        var recorded: [(String, String)] = []
        try FS.mkdirs(dst)
        try FS.walk(src) { dir, dirs, files in
            let rel = dir == src ? "" : String(dir.dropFirst(src.count + 1))
            let target = rel.isEmpty ? dst : FS.join(dst, rel)
            try FS.mkdirs(target)
            for f in files where !f.hasPrefix("._") {
                let s = FS.join(dir, f)
                if !FS.isRegularNoFollow(s) { continue }
                let data = try FS.readData(s)
                let d = FS.join(target, f)
                try FS.writePlain(d, data, mode: FS.isExecutableNoFollow(s) ? 0o755 : 0o644)
                recorded.append((d, Hash.sha256Hex(data)))
            }
            return dirs.filter { !$0.hasPrefix(".") }
        }
        return recorded
    }

    static func apply(_ plan: Plan, mount: String, pkgPaths: [String: String], corePath: String?,
                      progress: Progress?, configDir: String, updateDir: String? = nil) throws -> ApplyReport {
        if !plan.blockers.isEmpty {
            throw ApplyError("cannot apply blocked plan: " + plan.blockers.joined(separator: "; "))
        }
        guard FS.isDir(mount) else {
            throw ApplyError("card mount does not exist: \(mount)")
        }
        if plan.armAction != nil && corePath == nil {
            throw ApplyError("plan requires arming, but no core_path was provided")
        }
        var appPkgs: [String] = []
        for e in plan.packages {
            let pid = e["id"] as! String
            guard let p = pkgPaths[pid] else {
                throw ApplyError("missing local package path for '\(pid)'")
            }
            appPkgs.append(p)
        }
        progress?("prepare", 0, 1)
        var tmpDir: String?
        var keptRaw: [(String, String)] = []
        var extraVerified: [(String, String)] = []
        var wasBlocked = false
        defer {
            if let t = tmpDir { try? FS.remove(t) }
        }
        do {
            // "Remove Apps from my car" keeps the apps already on the card
            if plan.keepExistingApps {
                let g = FS.join(mount, "g80apps")
                if FS.isDir(g) {
                    let t = FS.join(NSTemporaryDirectory(), "g80inst_keep_\(UUID().uuidString)")
                    tmpDir = t
                    try FS.mkdirs(t)
                    for name in sortedByCodePoint(try FS.listdir(g)) where !name.hasPrefix(".") {
                        let appDir = FS.join(g, name)
                        if !FS.isDir(appDir) { continue }
                        if FS.isFile(FS.join(appDir, "app.json")) {
                            let out = FS.join(t, "\(name).g80pkg")
                            // keep the version the card says it has (app.json's version is the protocol's)
                            if (try? Package.packApp(appDir, out, version: Recognize.installedVersion(appDir))) != nil {
                                appPkgs.append(out)
                                continue
                            }
                        }
                        let backup = FS.join(t, "raw", name)
                        _ = try copyDirPlainWithHashes(appDir, backup)
                        keptRaw.append((name, backup))
                    }
                }
            }
            progress?("install", 0, 1)
            do {
                // The block comes off first: our own offer is made from the card's own version (Factory.swift).
                wasBlocked = try Factory.state(mount) == "blocked"
                let wantBlock = plan.blockFactory ?? wasBlocked
                try Factory.unblock(mount)
                try Card.install(mount, corePkg: corePath, arm: plan.armAction, updateDir: updateDir, appPkgs: appPkgs)
                for (name, backup) in keptRaw {
                    extraVerified += try copyDirPlainWithHashes(backup, FS.join(mount, "g80apps", name))
                }
                extraVerified += try writeInstalledRecords(mount, appPkgs)
                if let order = plan.appOrder, !order.isEmpty {
                    extraVerified += try writeAppOrder(mount, order)
                }
                if wantBlock {
                    extraVerified += try Factory.block(mount)
                    wasBlocked = false      // done: nothing to put back below
                }
            } catch let e as CardError {
                throw ApplyError("g80card install failed: \(e)")
            } catch let e as ReadBackError {
                // written, but it did not read back the same: the card is failing (err_verify)
                throw ApplyError("\(e)")
            } catch let e as POSIXFailure {
                // the card said no: a locked card (the switch on its side), a read-only mount, a full or worn
                // card; the plain words for that are err_write ("check that the lock switch is off")
                throw ApplyError("could not write to the card: \(e)")
            } catch let e as CocoaError {
                throw ApplyError("could not write to the card: \(e.localizedDescription)")
            }
            let removed = cleanDotUnderscore(mount)
            FS.syncVolume(mount)
            let (files, bytes) = try verifyWritten(mount, appPkgs: appPkgs, corePath: corePath, arm: plan.armAction,
                                                   extra: extraVerified, progress: progress)
            FS.syncVolume(mount)
            let st = try Card.state(mount)
            InstallerLog.write("apply mount=\(mount) action=\(plan.action) arm=\(plan.armAction ?? "None") apps=\(st.apps.isEmpty ? "none" : st.apps.joined(separator: ",")) verified_files=\(files) verified_bytes=\(bytes) removed_dots=\(removed) factory_update=\(try Factory.state(mount))", configDir: configDir)
            return ApplyReport(mount: mount, armAction: plan.armAction, apps: st.apps, verifiedFiles: files,
                               verifiedBytes: bytes, removedDotFiles: removed, state: st)
        } catch {
            if wasBlocked {
                do {
                    try Factory.block(mount)     // a run that failed half way must not leave the factory update open
                } catch let again {
                    InstallerLog.write("factory_block_failed mount=\(mount) error=\(again)", configDir: configDir)
                }
            }
            InstallerLog.write("apply_failed mount=\(mount) action=\(plan.action) error=\(error)", configDir: configDir)
            throw error
        }
    }
}
