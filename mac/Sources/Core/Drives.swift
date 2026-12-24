// Removable drives and safe eject, natively: FileManager's mounted volumes + DiskArbitration for what the
// disk is, NSWorkspace-free DADiskUnmount/DADiskEject for the eject (the reference shells out to diskutil).
import DiskArbitration
import Foundation

struct Drive: Equatable {
    let mount: String
    let label: String
    let fs: String
    let sizeBytes: Int64
    let freeBytes: Int64
    let device: String
    let kindHint: String  // sd | usb | removable
}

struct DriveError: Error, CustomStringConvertible {
    let description: String
    init(_ d: String) { description = d }
}

// feature: drives.list, drives.eject
enum Drives {
    /// Disk images count as drives only when this is set (tests attach a FAT image as a stand-in card).
    static var allowDiskImages: Bool {
        return ProcessInfo.processInfo.environment["G80_ALLOW_DISK_IMAGES"] == "1"
    }

    static func kindHint(_ desc: [String: Any]) -> String {
        let keys = [kDADiskDescriptionDeviceProtocolKey, kDADiskDescriptionMediaNameKey,
                    kDADiskDescriptionDeviceModelKey, kDADiskDescriptionDevicePathKey].map { $0 as String }
        let tokens = keys.map { "\(desc[$0] ?? "")" }.joined(separator: " ").lowercased()
        if tokens.contains("secure digital") || tokens.contains("card reader")
            || regexMatches("\\b(?:sd|sdhc|sdxc|microsd|mmc)\\b", tokens) {
            return "sd"
        }
        if tokens.contains("usb") {
            return "usb"
        }
        return "removable"
    }

    static func isDiskImage(_ desc: [String: Any]) -> Bool {
        let model = "\(desc[kDADiskDescriptionDeviceModelKey as String] ?? "")"
        let proto = "\(desc[kDADiskDescriptionDeviceProtocolKey as String] ?? "")"
        return model == "Disk Image" || proto == "Virtual Interface"
    }

    /// Mount points of network drives, from the kernel's own table (MNT_NOWAIT: no server is asked).
    static func networkMounts() -> Set<String> {
        let n = getfsstat(nil, 0, MNT_NOWAIT)
        guard n > 0 else { return [] }
        var table: [statfs] = Array(repeating: statfs(), count: Int(n) + 8)
        let got = getfsstat(&table, Int32(table.count * MemoryLayout<statfs>.stride), MNT_NOWAIT)
        guard got > 0 else { return [] }
        var out = Set<String>()
        for var fs in table.prefix(Int(got)) where fs.f_flags & UInt32(MNT_LOCAL) == 0 {
            out.insert(withUnsafePointer(to: &fs.f_mntonname) {
                $0.withMemoryRebound(to: CChar.self, capacity: Int(MAXPATHLEN)) { String(cString: $0) }
            })
        }
        return out
    }

    static func list() -> [Drive] {
        guard let session = DASessionCreate(kCFAllocatorDefault) else { return [] }
        let keys: [URLResourceKey] = [.volumeNameKey, .volumeTotalCapacityKey, .volumeAvailableCapacityKey,
                                      .volumeLocalizedFormatDescriptionKey, .volumeIsRootFileSystemKey,
                                      .volumeIsLocalKey]
        // no resource values here: asking a network drive for its size waits for its server
        let urls = FileManager.default.mountedVolumeURLs(includingResourceValuesForKeys: nil, options: [.skipHiddenVolumes]) ?? []
        let network = networkMounts()
        var out: [Drive] = []
        var seen = Set<String>()
        for url in urls {
            let mount = url.path
            if mount == "/" || mount.hasPrefix("/System/") || seen.contains(mount) || network.contains(mount) { continue }
            let rv = try? url.resourceValues(forKeys: Set(keys))
            if rv?.volumeIsRootFileSystem == true || rv?.volumeIsLocal == false { continue }
            guard let disk = DADiskCreateFromVolumePath(kCFAllocatorDefault, session, url as CFURL),
                  let desc = DADiskCopyDescription(disk) as? [String: Any] else { continue }
            if (desc[kDADiskDescriptionVolumeNetworkKey as String] as? Bool) == true { continue }
            let isInternal = (desc[kDADiskDescriptionDeviceInternalKey as String] as? Bool) ?? true
            let removable = (desc[kDADiskDescriptionMediaRemovableKey as String] as? Bool) ?? false
            let ejectable = (desc[kDADiskDescriptionMediaEjectableKey as String] as? Bool) ?? false
            if isDiskImage(desc) && !allowDiskImages { continue }
            if isInternal && !removable && !ejectable { continue }
            seen.insert(mount)
            let label = (desc[kDADiskDescriptionVolumeNameKey as String] as? String) ?? rv?.volumeName ?? FS.basename(mount)
            let fs = rv?.volumeLocalizedFormatDescription ?? (desc[kDADiskDescriptionVolumeKindKey as String] as? String) ?? ""
            let usage = FS.diskUsage(mount)
            let size = Int64(rv?.volumeTotalCapacity ?? Int(usage.total))
            let free = Int64(rv?.volumeAvailableCapacity ?? Int(usage.free))
            let bsd = (desc[kDADiskDescriptionMediaBSDNameKey as String] as? String) ?? ""
            out.append(Drive(mount: mount, label: label, fs: fs, sizeBytes: size, freeBytes: free,
                             device: bsd.isEmpty ? mount : "/dev/" + bsd, kindHint: kindHint(desc)))
        }
        return out
    }

    /// Every direct subfolder of `folder` is a drive (--fake-drives, as the reference's list_fake_drives).
    static func listFake(_ folder: String) -> [Drive] {
        let root = (folder as NSString).expandingTildeInPath
        guard FS.isDir(root) else { return [] }
        let names = ((try? FS.listdir(root)) ?? []).sorted { $0.lowercased() < $1.lowercased() }
        var out: [Drive] = []
        for n in names where !n.hasPrefix(".") {
            let p = FS.join(root, n)
            guard FS.isDir(p) else { continue }
            let u = FS.diskUsage(p)
            let hasXml = FS.isFile(FS.join(p, ".lge.upgrade.xml")) || FS.isFile(FS.join(p, "g80apps", ".installer", "stash", ".lge.upgrade.xml"))
            out.append(Drive(mount: p, label: n, fs: "FAT32", sizeBytes: u.total, freeBytes: u.free,
                             device: "fake://\(n)", kindHint: hasXml ? "sd" : "usb"))
        }
        return out
    }

    private final class Result {
        var error: String?
        let done = DispatchSemaphore(value: 0)
    }

    /// sync, unmount the whole disk, eject it. Throws DriveError with the system's reason.
    static func eject(_ mount: String) throws {
        if mount.isEmpty || mount == "/" {
            throw DriveError("refusing to eject invalid mount '\(mount)'")
        }
        FS.syncVolume(mount)
        guard let session = DASessionCreate(kCFAllocatorDefault) else {
            throw DriveError("no DiskArbitration session")
        }
        let queue = DispatchQueue(label: "g80.eject")
        DASessionSetDispatchQueue(session, queue)
        defer { DASessionSetDispatchQueue(session, nil) }
        guard let vol = DADiskCreateFromVolumePath(kCFAllocatorDefault, session, URL(fileURLWithPath: mount) as CFURL) else {
            throw DriveError("\(mount) is not a mounted disk")
        }
        let whole = DADiskCopyWholeDisk(vol) ?? vol

        let unmount = Result()
        let unmountCtx = Unmanaged.passRetained(unmount).toOpaque()
        DADiskUnmount(whole, DADiskUnmountOptions(kDADiskUnmountOptionWhole), { _, dissenter, ctx in
            let r = Unmanaged<Result>.fromOpaque(ctx!).takeRetainedValue()
            if let d = dissenter {
                r.error = (DADissenterGetStatusString(d) as String?) ?? String(format: "status 0x%08x", DADissenterGetStatus(d))
            }
            r.done.signal()
        }, unmountCtx)
        if unmount.done.wait(timeout: .now() + 60) == .timedOut {
            throw DriveError("unmount of \(mount) timed out")
        }
        if let e = unmount.error {
            throw DriveError("could not unmount \(mount): \(e)")
        }

        let ej = Result()
        let ejCtx = Unmanaged.passRetained(ej).toOpaque()
        DADiskEject(whole, DADiskEjectOptions(kDADiskEjectOptionDefault), { _, dissenter, ctx in
            let r = Unmanaged<Result>.fromOpaque(ctx!).takeRetainedValue()
            if let d = dissenter {
                r.error = (DADissenterGetStatusString(d) as String?) ?? String(format: "status 0x%08x", DADissenterGetStatus(d))
            }
            r.done.signal()
        }, ejCtx)
        if ej.done.wait(timeout: .now() + 60) == .timedOut {
            throw DriveError("eject of \(mount) timed out")
        }
        // A built-in SD slot or a disk image may refuse the physical eject once unmounted; the card is safe
        // to pull then, as Finder's Eject leaves it.
        if let e = ej.error, FS.isDir(mount) && FileManager.default.isReadableFile(atPath: mount) {
            throw DriveError("could not eject \(mount): \(e)")
        }
    }
}
