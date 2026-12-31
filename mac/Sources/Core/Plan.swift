// Install / restore planning (SPLIT_PLAN section 6): g80installer/plan.py.
import Foundation

struct Plan {
    let action: String
    let packages: [Meta]
    let core: Meta?
    let armAction: String?
    let warnings: [String]
    let blockers: [String]
    let summaryLines: [String]
    let keepExistingApps: Bool
    let requiredBytes: Int64
    let appOrder: [String]?
    /// block the card's own factory update afterwards; nil: leave it as it was (Factory.swift)
    var blockFactory: Bool?
}

// feature: plan.version_gate, plan.space
enum Planner {
    static func nonMapMediaWarning(_ driveKindHint: String? = nil) -> String {
        if driveKindHint == "sd" { return t("card_sd_note") }
        if driveKindHint == "usb" { return t("card_usb_note") }
        return t("card_other_media_note")
    }

    static func entryWriteBytes(_ e: Meta) -> Int64 {
        if let kb = JSON.intValue(e["size_kb"]) {
            return Int64(kb) * 1024
        }
        return Int64(JSON.intValue(e["size"]) ?? 0)
    }

    static func carSoftwareWarning(_ sw: String, _ pkg: Meta) -> String? {
        let cars = (pkg["cars"] as? [String]) ?? []
        if cars.isEmpty || cars.contains(sw) {
            return nil
        }
        let label = (pkg["name"] as? String) ?? (pkg["id"] as? String) ?? "This package"
        return "Your car's software is \(sw); \(label) was tested on \(cars.joined(separator: ", ")). It will most likely work. The car checks every file before it changes anything."
    }

    static func sv(_ s: String?) -> Semver? {
        guard let s = s else { return nil }
        return try? Semver.parse(s)
    }

    static func make(_ info: CardInfo, _ selected: [Meta], _ core: Meta?, action: String = "install",
                     driveKindHint: String? = nil, appOrder: [String]? = nil,
                     blockFactory: Bool? = nil) -> Plan {
        var warnings: [String] = []
        var blockers: [String] = []
        var summary: [String] = []
        func add(_ list: inout [String], _ s: String) {
            if !list.contains(s) { list.append(s) }
        }
        if info.kind == "magic" {
            add(&blockers, "This is a magic card (AppUpgrade.oem / g80mod/oem_stock). Refused: one card, one job.")
        }
        for p in info.problems where p.contains("root AppUpgrade is our installer without an armed STATE") || p.contains("multiple .ver files") {
            add(&blockers, p)
        }
        let keep = action == "restore"
        var armAction: String?
        var toWrite: [Meta] = []
        if action == "restore" {
            if core == nil {
                add(&blockers, "Removing Apps from your car requires a core package (g80.core).")
            }
            armAction = "restore"
            if info.cardState == "disarming" {
                add(&warnings, "Card was half-disarmed (power cut during car disarm) and will be re-armed for restore.")
            }
            if !info.apps.isEmpty {
                summary.append("Arm card to restore factory SiriusXM Data (keeping existing apps: \(info.apps.joined(separator: ", "))).")
            } else {
                summary.append("Arm card to restore factory SiriusXM Data.")
            }
        } else {
            toWrite = selected
            let carLauncher = info.carReport?.launcherVersion
            let carShell = info.carReport?.shellVersion
            let carStatus = info.carReport?.status ?? "unknown"
            var needsCore = false
            if info.cardState == "disarming" {
                needsCore = true
                add(&warnings, "Card was half-disarmed (power cut during car disarm) and will be re-armed.")
            } else if ["unknown", "not_installed", "restored"].contains(carStatus) || carLauncher == nil {
                needsCore = true
            } else if let c = core, let cv = sv(c["version"] as? String), let cl = sv(carLauncher) {
                if cl < cv {
                    needsCore = true
                } else if let cs = c["shell"] as? String, !cs.isEmpty, let csv = sv(cs), let carS = sv(carShell), carS < csv {
                    needsCore = true
                }
            }
            var effectiveCore: String?
            if core == nil {
                if info.cardState == "disarming" {
                    add(&blockers, "Card is half-disarmed and needs a re-arm, which requires a core package.")
                } else if needsCore {
                    add(&warnings, "Car launcher state is unknown or not installed and no core package was supplied; only apps will be written.")
                }
                armAction = nil
                effectiveCore = carLauncher
            } else {
                let coreVer = core!["version"] as! String
                let coreShell = core!["shell"] as? String
                let alreadyArmed = info.cardState == "armed" && info.action == "install"
                    && info.armedLauncherVersion == coreVer
                    && (coreShell == nil || coreShell!.isEmpty || info.armedShellVersion == coreShell)
                armAction = (needsCore && !alreadyArmed) ? "install" : nil
                if needsCore {
                    effectiveCore = coreVer
                } else if let cl = sv(carLauncher), let cv = sv(coreVer), cl >= cv {
                    effectiveCore = carLauncher
                } else {
                    effectiveCore = coreVer
                }
            }
            var seen = Set<String>()
            for pkg in selected {
                let pid = (pkg["id"] as? String) ?? ""
                if seen.contains(pid) {
                    add(&blockers, "Duplicate package selected: \(pid)")
                    continue
                }
                seen.insert(pid)
                let media = (pkg["media"] as? [String]).flatMap { $0.isEmpty ? nil : $0 } ?? ["sd", "usb"]
                if !media.contains(info.medium) {
                    if media.contains("sd") && info.medium == "usb" {
                        add(&warnings, nonMapMediaWarning(driveKindHint))
                    } else {
                        add(&blockers, "Package \(pid) is not supported on medium '\(info.medium)'.")
                    }
                }
                if let req = pkg["requires"] as? [String: Any], let rc = req["core"] as? String, rc.hasPrefix(">=") {
                    let minCore = String(rc.dropFirst(2))
                    if effectiveCore == nil {
                        add(&blockers, "Package \(pid) requires core \(rc), but no core version is available.")
                    } else if let e = sv(effectiveCore), let m = sv(minCore), e < m {
                        add(&blockers, "Package \(pid) requires core \(rc), but the car will have \(effectiveCore!).")
                    }
                }
                if let sw = info.cardSwVersion, let w = carSoftwareWarning(sw, pkg) {
                    add(&warnings, w)
                }
            }
            if armAction != nil, let c = core, let sw = info.cardSwVersion, let w = carSoftwareWarning(sw, c) {
                add(&warnings, w)
            }
            let removed = info.apps.filter { !seen.contains($0) }
            let desc = selected.isEmpty ? "(none)" : selected.map { "\($0["id"] ?? "")" }.joined(separator: ", ")
            summary.append("Apps on card (\(info.medium)): \(desc). g80apps/ is replaced as a whole (only selected apps are kept; Documents/ is untouched).")
            if !removed.isEmpty {
                summary.append("Existing unselected apps that will be removed: \(removed.joined(separator: ", ")).")
            }
            if armAction == "install", let c = core {
                summary.append("Card will be armed (install) with g80.core \(c["version"]!) — press Settings > Update in the car.")
            } else if info.cardState == "armed" && info.action == "install" {
                summary.append("Card is already armed with this core — existing installer payload is kept.")
            } else {
                summary.append("Core is already up to date on the car — card will not be armed (apps ready immediately).")
            }
        }
        var total = toWrite.reduce(Int64(0)) { $0 + entryWriteBytes($1) }
        if armAction != nil, let c = core {
            total += entryWriteBytes(c)
        }
        var maxFree = 0
        for p in toWrite {
            maxFree = max(maxFree, JSON.intValue(p["min_free_mb"]) ?? 0)
        }
        if armAction != nil, let c = core {
            maxFree = max(maxFree, JSON.intValue(c["min_free_mb"]) ?? 0)
        }
        let required = total + Int64(maxFree) * 1024 * 1024
        if info.freeBytes < required {
            add(&blockers, "Not enough free space on card: need \(format1(Double(required) / 1048576)) MB (packages + \(maxFree) MB required free), only \(format1(Double(info.freeBytes) / 1048576)) MB free.")
        }
        return Plan(action: action, packages: toWrite, core: core, armAction: armAction, warnings: warnings,
                    blockers: blockers, summaryLines: summary, keepExistingApps: keep, requiredBytes: required,
                    appOrder: (appOrder?.isEmpty == false) ? appOrder : nil, blockFactory: blockFactory)
    }
}
