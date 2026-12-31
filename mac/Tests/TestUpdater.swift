// The self-updater end to end, offline: a URLProtocol stub plays GitHub (302 for /releases/latest, the zip
// for the asset); a copy of the built app is replaced by a re-versioned, re-signed copy of itself.
import Foundation

final class StubGitHub: URLProtocol {
    static var latestTag = "v9.9.9"
    static var assetZip = Data()
    static var heads = 0
    static var gets = 0

    override class func canInit(with request: URLRequest) -> Bool { return true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { return request }

    override func startLoading() {
        let url = request.url!
        if url.path.hasSuffix("/releases/latest") {
            StubGitHub.heads += 1
            let r = HTTPURLResponse(url: url, statusCode: 302, httpVersion: "HTTP/1.1",
                                    headerFields: ["Location": "https://github.com/x/y/releases/tag/\(StubGitHub.latestTag)"])!
            client?.urlProtocol(self, didReceive: r, cacheStoragePolicy: .notAllowed)
            client?.urlProtocolDidFinishLoading(self)
        } else if url.path.hasSuffix("/G80-Apps-macOS.zip") {
            StubGitHub.gets += 1
            let r = HTTPURLResponse(url: url, statusCode: 200, httpVersion: "HTTP/1.1",
                                    headerFields: ["Content-Length": "\(StubGitHub.assetZip.count)"])!
            client?.urlProtocol(self, didReceive: r, cacheStoragePolicy: .notAllowed)
            client?.urlProtocol(self, didLoad: StubGitHub.assetZip)
            client?.urlProtocolDidFinishLoading(self)
        } else {
            let r = HTTPURLResponse(url: url, statusCode: 404, httpVersion: "HTTP/1.1", headerFields: [:])!
            client?.urlProtocol(self, didReceive: r, cacheStoragePolicy: .notAllowed)
            client?.urlProtocolDidFinishLoading(self)
        }
    }

    override func stopLoading() {}
}

func bundleVersion(_ app: String) -> String? {
    return (NSDictionary(contentsOfFile: FS.join(app, "Contents", "Info.plist")) as? [String: Any])?["CFBundleShortVersionString"] as? String
}

/// A copy of `app` that says `version`, signed again (ad hoc), zipped as the release workflow does.
func makeReleaseZip(_ app: String, version: String, into dir: String) -> Data? {
    let stage = FS.join(dir, "stage-\(version)")
    try? FS.remove(stage)
    try? FS.mkdirs(stage)
    let copy = FS.join(stage, "G80 Apps.app")
    _ = run("/usr/bin/ditto", [app, copy])
    let plist = FS.join(copy, "Contents", "Info.plist")
    _ = run("/usr/bin/plutil", ["-replace", "CFBundleShortVersionString", "-string", version, plist])
    _ = run("/usr/bin/plutil", ["-replace", "CFBundleVersion", "-string", version, plist])
    let (rc, out) = run("/usr/bin/codesign", ["--force", "--sign", "-", "--timestamp=none", copy])
    if rc != 0 {
        print("    codesign: \(out)")
        return nil
    }
    let zip = FS.join(dir, "G80-Apps-macOS-\(version).zip")
    _ = run("/usr/bin/ditto", ["-c", "-k", "--keepParent", copy, zip])
    return try? FS.readData(zip)
}

func updaterTests(_ t: T, _ env: TestEnv) {
    t.section("self-updater (stubbed GitHub, a real app bundle)")
    guard let app = env.app, FS.isDir(app), let current = bundleVersion(app) else {
        t.skip("no --app (mac/build.sh passes the built app)")
        return
    }
    let work = env.scratch("updater")
    let installDir = FS.join(work, "Applications")
    try? FS.mkdirs(installDir)
    let installed = FS.join(installDir, "G80 Apps.app")
    _ = run("/usr/bin/ditto", [app, installed])
    guard let zip = makeReleaseZip(app, version: "9.9.9", into: work) else {
        t.ok(false, "a re-versioned release zip")
        return
    }
    let saved = HTTP.configuration
    let conf = URLSessionConfiguration.ephemeral
    conf.protocolClasses = [StubGitHub.self]
    HTTP.configuration = conf
    defer { HTTP.configuration = saved }
    StubGitHub.assetZip = zip
    StubGitHub.latestTag = "v9.9.9"

    let cfg = UpdaterConfig(latestURL: "https://github.com/x/y/releases/latest",
                            assetURLFormat: "https://github.com/x/y/releases/download/%@/G80-Apps-macOS.zip",
                            appPath: installed, bundleId: "org.g80apps.installer", currentVersion: current)
    var u = Updater(cfg)
    u.start()
    t.eq(u.displayStatus, "Up to date (v\(current))", "status before a check")
    u.checkNow()
    t.ok(u.isUpdatePending, "9.9.9 found, downloaded, checked and staged")
    t.eq(u.displayStatus, "Updating on restart (v\(current) -> v9.9.9)", "the status line")
    t.ok(FS.isDir(u.newPath) && !FS.exists(u.downloadPath), "staged as .G80 Apps.app.new, download removed")
    t.eq(bundleVersion(installed), current, "the running copy is untouched until quit")
    u.applyPending()
    t.eq(bundleVersion(installed), "9.9.9", "on quit: the new version is in place")
    t.ok(FS.isDir(u.oldPath), "the old one kept as .G80 Apps.app.old")
    t.eq(run("/usr/bin/codesign", ["--verify", "--strict", installed]).0, 0, "the new copy's signature holds")

    // the next launch (as 9.9.9) cleans up and finds nothing newer
    u = Updater(UpdaterConfig(latestURL: cfg.latestURL, assetURLFormat: cfg.assetURLFormat, appPath: installed,
                              bundleId: cfg.bundleId, currentVersion: "9.9.9"))
    u.start()
    t.ok(!FS.exists(u.oldPath), "next launch deletes .old")
    let gets = StubGitHub.gets
    u.checkNow()
    t.ok(!u.isUpdatePending && StubGitHub.gets == gets, "same version: nothing downloaded")

    // a release whose app is not the version its tag says is not staged
    StubGitHub.latestTag = "v10.0.0"
    u.checkNow()
    t.ok(!u.isUpdatePending && !FS.exists(u.newPath), "tag 10.0.0 with a 9.9.9 app inside: refused")

    // a zip that is not an app
    StubGitHub.assetZip = Data("not a zip".utf8)
    u.checkNow()
    t.ok(!u.isUpdatePending && !FS.exists(u.newPath), "a broken download: refused, nothing left behind")
    t.ok(((try? FS.listdir(installDir)) ?? []) == ["G80 Apps.app"], "the folder holds only the app")

    // a copy it cannot replace (read-only folder) never downloads
    let ro = FS.join(work, "ReadOnly")
    try? FS.mkdirs(ro)
    let roApp = FS.join(ro, "G80 Apps.app")
    _ = run("/usr/bin/ditto", [app, roApp])
    chmod(ro, 0o555)
    let ur = Updater(UpdaterConfig(latestURL: cfg.latestURL, assetURLFormat: cfg.assetURLFormat, appPath: roApp,
                                   bundleId: cfg.bundleId, currentVersion: current))
    StubGitHub.latestTag = "v9.9.9"
    StubGitHub.assetZip = zip
    let g2 = StubGitHub.gets
    ur.checkNow()
    t.ok(!ur.isUpdatePending && StubGitHub.gets == g2, "read-only folder: updates stay off")
    chmod(ro, 0o755)

    if env.live {
        HTTP.configuration = saved
        let loc = HTTP.redirectLocation("https://github.com/VladislavEkimtcov/g80-installer/releases/latest", timeout: 15)
        print("    live: Location = \(loc ?? "none") -> version \(Updater.versionFromLocation(loc) ?? "none")")
        t.ok(loc != nil, "live: GitHub answers /releases/latest with a redirect")
    }
}

func driveTests(_ t: T, _ env: TestEnv) {
    t.section("drives")
    let found = Drives.list()
    t.ok(true, "native drive list runs (\(found.count) removable drive(s) here)")
    for d in found {
        print("    \(d.label) \(d.fs) \(formatBytes(d.sizeBytes)) \(d.kindHint) at \(d.mount)")
    }
    guard env.diskImage else {
        t.skip("FAT disk image check (--disk-image)")
        return
    }
    // a FAT32 image stands in for a USB stick: real msdos writes, real unmount + eject
    let work = env.scratch("disk")
    let img = FS.join(work, "stick.dmg")
    let name = "G80T\(getpid() % 10000)"
    var (rc, out) = run("/usr/bin/hdiutil", ["create", "-size", "64m", "-fs", "MS-DOS FAT32", "-volname", name, "-layout", "MBRSPUD", img])
    t.eq(rc, 0, "FAT32 image made \(rc == 0 ? "" : out)")
    // visible (no -nobrowse): owners' drives are never hidden volumes, and the list skips hidden ones
    (rc, out) = run("/usr/bin/hdiutil", ["attach", img])
    t.eq(rc, 0, "attached")
    let mount = out.split(separator: "\n").compactMap { line -> String? in
        guard let r = line.range(of: "/Volumes/") else { return nil }
        return String(line[r.lowerBound...]).trimmingCharacters(in: .whitespaces)
    }.first ?? ""
    defer {
        // only this test's own image, whatever happened
        if FS.isDir(mount) { _ = run("/usr/bin/hdiutil", ["detach", mount, "-force"]) }
    }
    setenv("G80_ALLOW_DISK_IMAGES", "1", 1)
    defer { unsetenv("G80_ALLOW_DISK_IMAGES") }
    let d = Drives.list().first { $0.mount == mount }
    t.ok(d != nil, "the image is listed as a drive (\(mount))")
    t.ok(d.map { $0.fs.lowercased().contains("fat") || $0.fs.lowercased().contains("dos") } ?? false, "its file system reads as FAT (\(d?.fs ?? ""))")
    unsetenv("G80_ALLOW_DISK_IMAGES")
    t.ok(!Drives.list().contains { $0.mount == mount }, "disk images are not offered to owners")
    setenv("G80_ALLOW_DISK_IMAGES", "1", 1)

    // what Finder and macOS leave on a FAT card: a "._" file for a file's extended attributes, and one on its own.
    // Looked for with stat, not with a listing: the listing is what missed them (issue g80-platform#2)
    let notes = FS.join(mount, "notes.txt")
    try? FS.writePlain(notes, Data("mine".utf8))
    let tag = run("/usr/bin/xattr", ["-w", "com.example.g80", "1", notes])
    t.eq(tag.0, 0, "an attribute set on a file")
    let sweep = [FS.join(mount, "._notes.txt"), FS.join(mount, "._orphan"), FS.join(mount, "g80apps", "q20", "._left")]
    try? FS.writePlain(sweep[1], Data("x".utf8))
    try? FS.writePlain(sweep[2], Data("x".utf8))
    t.ok(sweep.allSatisfy { FS.lexists($0) }, "._ files are on the card")
    let listed = (try? FS.listdir(mount)) ?? []
    t.ok(listed.contains("._notes.txt") && listed.contains("._orphan"), "the listing shows them")
    t.eq(Applier.cleanDotUnderscore(mount), 3, "the sweep removes all three")
    t.ok(sweep.allSatisfy { !FS.lexists($0) }, "and they are gone")
    t.eq((try? FS.readData(notes)) ?? Data(), Data("mine".utf8), "the file itself stays")
    _ = run("/usr/bin/xattr", ["-w", "com.example.g80", "1", notes])
    try? FS.writePlain(sweep[1], Data("x".utf8))
    try? FS.remove(FS.join(mount, "g80apps"))

    let flow = Flow(configDir: FS.join(work, "cfg"), listDrives: { Drives.list().filter { $0.mount == mount } },
                    overrideSource: FS.join(env.spec, "vectors", "source"), today: { "2026-12-17" })
    flow.nextFromWelcome(background: false)
    t.eq(flow.state, .card, "the stick is read")
    flow.toggleApp("q20", true)
    t.ok(flow.startInstall(background: false), "Install starts")
    t.ok((flow.applyReport?.removedDotFiles ?? 0) >= 2, "Install removes them too (\(flow.applyReport?.removedDotFiles ?? 0))")
    t.eq(flow.state, .done, "done on a real FAT volume (\(flow.errorMessage))")
    t.eq(flow.ejectWarning, nil, "ejected with the native unmount + eject")
    t.ok(!FS.isDir(mount) || ((try? FS.listdir(mount)) ?? []).isEmpty, "the volume is gone")
    (rc, out) = run("/usr/bin/hdiutil", ["attach", "-nobrowse", "-readonly", img])
    t.eq(rc, 0, "re-attached read-only")
    let m2 = out.split(separator: "\n").compactMap { line -> String? in
        guard let r = line.range(of: "/Volumes/") else { return nil }
        return String(line[r.lowerBound...]).trimmingCharacters(in: .whitespaces)
    }.first ?? ""
    let names = (try? FS.listdir(m2)) ?? []
    var dots: [String] = []
    try? FS.walk(m2) { dir, dirs, files in
        dots += files.filter { $0.hasPrefix("._") }.map { FS.join(dir, $0) }
        return dirs.filter { !$0.hasPrefix(".") || $0 == ".installer" }
    }
    t.ok(!FS.lexists(FS.join(m2, "._notes.txt")) && !FS.lexists(FS.join(m2, "._orphan")), "after re-attach: no ._ files at the root")
    t.ok(names.contains("g80apps") && names.contains("AppUpgrade"), "after re-attach: apps and our AppUpgrade are there")
    t.ok(dots.isEmpty, "no ._ AppleDouble files anywhere we wrote (\(dots.prefix(3)))")
    let st = try? Card.state(m2)
    t.eq(st?.apps ?? [], ["q20"], "card state reads back: q20")
    _ = run("/usr/bin/hdiutil", ["detach", m2, "-force"])
}
