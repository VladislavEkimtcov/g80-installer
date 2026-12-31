// The screen state machine and its workers: g80installer/flow.py. No AppKit here, so the tests (and the
// emulator dry run) drive every screen headlessly; the window only renders `state` and calls these methods.
import Foundation

enum FlowState: String {
    case welcome, insert, card, backup, sources, preparing, done, error
}

struct FlowEvent {
    let kind: String
    let data: [String: Any]
}

struct AppOption {
    let id: String
    let name: String
    let version: String
    let sizeBytes: Int64
    let description: String
    let entry: Meta
    let allowed: Bool
    let reason: String?
    let selectedByDefault: Bool
    var installedVersion: String? = nil
    /// The added source it comes from; nil: the default source.
    var sourceName: String? = nil

    /// On the card in an older version than the one offered.
    var isUpdate: Bool {
        guard allowed, let i = installedVersion, let iv = try? Semver.parse(i), let ov = try? Semver.parse(version) else {
            return false
        }
        return iv < ov
    }
}

// feature: card.app_order
/// Order (app_id, name) pairs by explicit orderIds first, then alphabetically by name (case-insensitive).
func sortAppOrder(_ items: [(String, String)], _ orderIds: [String] = []) -> [String] {
    var rank: [String: Int] = [:]
    for aid in orderIds where rank[aid] == nil {
        rank[aid] = rank.count
    }
    let fallback = rank.count
    return items.sorted { a, b in
        let ra = rank[a.0] ?? fallback
        let rb = rank[b.0] ?? fallback
        if ra != rb { return ra < rb }
        let la = a.1.lowercased()
        let lb = b.1.lowercased()
        if la != lb { return codePointLess(la, lb) }
        if a.1 != b.1 { return codePointLess(a.1, b.1) }
        return codePointLess(a.0, b.0)
    }.map { $0.0 }
}

// feature: card.update_offer
/// What has a newer version here than on this card or in the car (spec/cases/update_offer.json): update_lines.
func updateLines(_ info: CardInfo, _ core: Meta?, _ options: [AppOption]) -> [String] {
    var lines: [String] = []
    if let c = core, let cv = c["version"] as? String, let coreV = try? Semver.parse(cv) {
        var have: String?
        if let r = info.carReport, r.status == "installed" {
            have = r.launcherVersion
        }
        if have == nil && info.cardState == "armed" && info.action == "install" {
            have = info.armedLauncherVersion
        }
        var newer = false
        if let h = have, let hv = try? Semver.parse(h) {
            newer = hv < coreV
            if newer, info.cardState == "armed", info.action == "install", let a = info.armedLauncherVersion,
               let av = try? Semver.parse(a), av >= coreV {
                newer = false  // already on this card, waiting for the car to run it
            }
        }
        if newer, let h = have {
            lines.append(t("card_update_line", ["name": t("card_update_system_name"), "old": h, "new": cv]))
        }
    }
    for o in options where o.isUpdate {
        lines.append(t("card_update_line", ["name": o.name, "old": o.installedVersion ?? "", "new": o.version]))
    }
    return lines
}

struct SourcePreview {
    let url: String
    let name: String
    let keyId: String
    let pubkeyText: String
    let trustWarning: String
}

struct CardSummary {
    var title = ""
    var swLine = ""
    var carLine = ""
    var onCardLine = ""
    var notes: [String] = []
    var spaceLine = ""
    var blockerText: String?
    var canContinue = false
    var canRemove = false
    var updates: [String] = []
    var primaryText = ""
    var customOrder = false
    /// nil: the card has no factory update, so there is nothing to choose
    var blockFactory: Bool?
    var blockFactoryNote = ""
}

/// format_bytes: plain MB/GB/KB.
func formatBytes(_ n: Int64) -> String {
    let d = Double(n)
    if n >= 1 << 30 { return format1(d / Double(1 << 30)) + " GB" }
    if n >= 1 << 20 { return format1(d / Double(1 << 20)) + " MB" }
    if n >= 1024 { return format1(d / 1024) + " KB" }
    return "\(n) B"
}

final class Flow {
    let configDir: String
    private let listDrivesFn: () throws -> [Drive]
    private let ejectFn: (String) throws -> Void
    private let overrideSource: String?
    private let todayFn: () -> String
    var onEvent: ((FlowEvent) -> Void)?

    private let lock = NSRecursiveLock()
    private let workers = DispatchGroup()
    private let workQueue = DispatchQueue(label: "g80.flow.worker", attributes: .concurrent)
    private var polling = false

    // public state, read by the window and the tests
    private(set) var state: FlowState = .welcome
    private(set) var drives: [Drive] = []
    private(set) var selectedDrive: Drive?
    private(set) var cardInfo: CardInfo?
    private(set) var loadingCard = false
    private var autoSelectSingle = true

    private(set) var coreEntry: Meta?
    private(set) var appOptions: [AppOption] = []
    private(set) var selectedAppIds = Set<String>()
    private(set) var customAppOrder = false
    private var draftOrderIds: [String]? = nil
    private var orderExplicit = false
    private(set) var plan: Plan?
    private var pkgLocalDirs: [String: String?] = [:]

    private(set) var ejectAfterInstall = true
    private(set) var blockFactoryUpdate = true
    private(set) var preparingAction = "install"
    private(set) var progressFraction = 0.0
    private(set) var progressText = ""
    private(set) var applyReport: ApplyReport?
    private(set) var doneMessage = ""
    private(set) var ejectWarning: String?

    private(set) var backupInProgress = false
    private(set) var backupDone = false
    private(set) var backupPath: String?
    private(set) var backupCount = 0
    private(set) var backupError: String?
    private(set) var backupProgressText = ""
    private(set) var backupProgressFraction = 0.0

    private(set) var sourcesList: [Source] = []
    private(set) var pendingSource: SourcePreview?
    private(set) var sourceChecking = false
    private(set) var sourceError: String?
    private(set) var sourceStatus: String?
    /// The third-party sources on offer; nil: not loaded (yet).
    private(set) var listedSources: [ListedSource]?
    private(set) var listedLoading = false
    /// The check on screen was started from that list, not by address.
    private(set) var sourceFromList = false
    private var appSources: [String: String] = [:]
    private(set) var failedSources: [String] = []
    private var returnFromSources: FlowState = .welcome
    private var sourcesDirty = false

    private(set) var errorTitle = ""
    private(set) var errorMessage = ""
    private(set) var canSaveReport = true
    private var errorBackState: FlowState = .insert

    init(configDir: String? = nil, listDrives: (() throws -> [Drive])? = nil, eject: ((String) throws -> Void)? = nil,
         overrideSource: String? = nil, today: (() -> String)? = nil) {
        self.configDir = configDir ?? Config.defaultDir
        self.listDrivesFn = listDrives ?? { Drives.list() }
        self.ejectFn = eject ?? { try Drives.eject($0) }
        self.overrideSource = overrideSource
        self.todayFn = today ?? {
            let f = DateFormatter()
            f.locale = Locale(identifier: "en_US_POSIX")
            f.dateFormat = "yyyy-MM-dd"
            return f.string(from: Date())
        }
        sourcesList = Sources.list(self.configDir)
    }

    private func locked<T>(_ body: () throws -> T) rethrows -> T {
        lock.lock()
        defer { lock.unlock() }
        return try body()
    }

    func isBusy() -> Bool {
        return locked { state == .preparing || (state == .backup && backupInProgress) }
    }

    private func emit(_ kind: String, _ data: [String: Any] = [:]) {
        onEvent?(FlowEvent(kind: kind, data: data))
    }

    private func run(background: Bool, _ fn: @escaping () -> Void) {
        if !background {
            fn()
            return
        }
        workers.enter()
        workQueue.async {
            fn()
            self.workers.leave()
        }
    }

    /// Tests: wait for the running workers.
    @discardableResult
    func waitIdle(timeout: TimeInterval = 15) -> Bool {
        return workers.wait(timeout: .now() + timeout) == .success
    }

    private func log(_ m: String) {
        InstallerLog.write(m, configDir: configDir)
    }

    // MARK: navigation

    func nextFromWelcome(autoPoll: Bool = true, background: Bool = true) {
        locked {
            state = .insert
            selectedDrive = nil
            cardInfo = nil
            loadingCard = false
            autoSelectSingle = true
        }
        emit("state_changed", ["state": "insert"])
        if autoPoll {
            pollDrives(background: background)
        }
    }

    func startOver() {
        if isBusy() { return }
        locked {
            state = .welcome
            selectedDrive = nil
            cardInfo = nil
            appOptions = []
            selectedAppIds = []
            customAppOrder = false
            draftOrderIds = nil
            orderExplicit = false
            plan = nil
            applyReport = nil
            doneMessage = ""
            ejectWarning = nil
            errorTitle = ""
            errorMessage = ""
        }
        emit("state_changed", ["state": "welcome"])
    }

    func back() {
        if isBusy() { return }
        switch state {
        case .insert:
            locked { state = .welcome }
            emit("state_changed", ["state": "welcome"])
        case .card:
            locked {
                state = .insert
                selectedDrive = nil
                cardInfo = nil
                autoSelectSingle = false
            }
            emit("state_changed", ["state": "insert"])
            pollDrives(background: false)
        case .backup:
            locked {
                state = .card
                backupError = nil
            }
            emit("state_changed", ["state": "card"])
        case .sources:
            backFromSources()
        case .error:
            let target = errorBackState
            if target == .card && cardInfo != nil {
                locked { state = .card }
                emit("state_changed", ["state": "card"])
            } else if target == .insert {
                locked {
                    state = .insert
                    selectedDrive = nil
                    cardInfo = nil
                    autoSelectSingle = false
                }
                emit("state_changed", ["state": "insert"])
            } else {
                startOver()
            }
        case .done:
            startOver()
        default:
            break
        }
    }

    // MARK: drives

    // feature: flow.insert_poll
    func pollDrives(background: Bool = true) {
        if state != .insert || loadingCard { return }
        if background {
            let go: Bool = locked {
                if polling { return false }
                polling = true
                return true
            }
            if !go { return }
            run(background: true) {
                self.doPollDrives()
                self.locked { self.polling = false }
            }
        } else {
            doPollDrives()
        }
    }

    private func doPollDrives() {
        var found: [Drive] = []
        do {
            found = try listDrivesFn()
        } catch {
            log("list_drives_failed error=\(error)")
        }
        let auto: Bool? = locked {
            if state != .insert || loadingCard { return nil }
            let changed = drives != found
            drives = found
            if autoSelectSingle && found.count == 1 { return true }
            return changed ? false : nil
        }
        if auto == true {
            inspectAndLoadCard(found[0])
        } else if auto == false {
            emit("drives_updated", ["count": found.count])
        }
    }

    func selectDrive(_ d: Drive, background: Bool = true) {
        locked {
            loadingCard = true
            selectedDrive = d
        }
        emit("drives_updated", ["loading": true])
        run(background: background) { self.inspectAndLoadCard(d) }
    }

    private func loadCatalog() throws -> (Meta?, [Meta]) {
        var dirs: [String: String?] = [:]
        var indexes: [(Meta, String?)] = []
        var addedNames: [String?] = []  // beside indexes: the name of an added source, else nil
        var failed: [String] = []
        if let o = overrideSource {
            let norm = Sources.normalize(o)
            if let ld = Sources.localDir(norm), FS.isDir(ld) {
                let (idx, dir) = try Sources.fetchLocalFolder(ld, configDir: configDir)
                indexes.append((idx, dir))
            } else {
                indexes.append((try Sources.fetch(source: nil, url: norm, configDir: configDir, allowTofu: true, pinOnTofu: false), nil))
            }
        } else {
            let configured = Sources.list(configDir)
            let hasCustom = configured.contains { !$0.isDefault }
            for s in configured {
                if s.isDefault && s.pubkeyText == nil && hasCustom { continue }
                let idx: Meta
                do {
                    idx = try Sources.fetch(source: s, url: nil, configDir: configDir)
                } catch {
                    // feature: sources.skip_failed
                    if s.isDefault || indexes.isEmpty { throw error }
                    log("added_source_failed url=\(s.url) error=\(error)")
                    failed.append(s.name)
                    continue
                }
                addedNames.append(s.isDefault ? nil : s.name)
                indexes.append((idx, Sources.localDir(Sources.normalize(s.url))))
            }
        }
        var core: Meta?
        var apps: [Meta] = []
        let owners = Sources.packageOwners(indexes.map { $0.0 })
        var from: [String: String] = [:]
        for (id, pos) in owners where pos < addedNames.count {
            if let n = addedNames[pos] { from[id] = n }
        }
        for (pos, (idx, ldir)) in indexes.enumerated() {
            for pkg in (idx["packages"] as? [Meta]) ?? [] {
                if owners[(pkg["id"] as? String) ?? ""] != pos { continue }
                dirs["\(pkg["id"] ?? "")\u{0}\(pkg["version"] ?? "")"] = ldir
                let type = pkg["type"] as? String
                if type == "system" && (pkg["id"] as? String) == "g80.core" {
                    if core == nil || ((try? Semver.parse(pkg["version"] as! String))! > (try? Semver.parse(core!["version"] as! String))!) {
                        core = pkg
                    }
                } else if type == "app" {
                    apps.append(pkg)
                }
            }
        }
        locked {
            pkgLocalDirs = dirs
            appSources = from
            failedSources = failed
        }
        return (core, apps)
    }

    // feature: card.app_list, card.app_order
    private func buildAppOptions(_ info: CardInfo, _ core: Meta?, _ all: [Meta], driveKindHint: String? = nil,
                                 orderIds: [String] = []) -> [AppOption] {
        let effective: String? = (core?["version"] as? String) ?? info.carReport?.launcherVersion.flatMap { $0.isEmpty ? nil : $0 }
        var byId: [String: [Meta]] = [:]
        for p in all {
            byId[p["id"] as! String, default: []].append(p)
        }
        let ids = byId.keys.sorted(by: codePointLess)
        var out: [AppOption] = []
        for pid in ids {
            let entries = byId[pid]!.sorted {
                (try! Semver.parse($0["version"] as! String)) > (try! Semver.parse($1["version"] as! String))
            }
            var chosen: Meta?
            var coreReason: String?
            if let eff = effective, let effV = try? Semver.parse(eff) {
                for c in entries {
                    if let req = (c["requires"] as? [String: Any])?["core"] as? String, req.hasPrefix(">="),
                       let m = try? Semver.parse(String(req.dropFirst(2))), effV < m {
                        continue
                    }
                    chosen = c
                    break
                }
            }
            if chosen == nil {
                chosen = entries[0]
                if let req = (chosen!["requires"] as? [String: Any])?["core"] as? String, req.hasPrefix(">=") {
                    coreReason = t("card_app_reason_core", ["req": String(req.dropFirst(2))])
                } else {
                    coreReason = t("card_app_reason_core", ["req": "latest"])
                }
            }
            let c = chosen!
            let media = (c["media"] as? [String]).flatMap { $0.isEmpty ? nil : $0 } ?? ["sd", "usb"]
            var allowed = true
            var reason: String?
            if let r = coreReason {
                allowed = false
                reason = r
            }
            let size: Int64 = JSON.intValue(c["size_kb"]).map { Int64($0) * 1024 } ?? Int64(JSON.intValue(c["size"]) ?? 0)
            let defaultTick = allowed && (info.apps.contains(pid) || (pid == "carplay" && (media.contains(info.medium) || driveKindHint == "sd")))
            out.append(AppOption(id: pid, name: (c["name"] as? String) ?? pid, version: c["version"] as! String,
                                 sizeBytes: size, description: (c["description"] as? String) ?? "", entry: c,
                                 allowed: allowed, reason: reason,
                                 selectedByDefault: defaultTick,
                                 installedVersion: info.appVersions[pid],
                                 sourceName: appSources[pid]))
        }
        let ordered = sortAppOrder(out.map { ($0.id, $0.name) }, orderIds)
        var byOpt: [String: AppOption] = [:]
        for o in out { byOpt[o.id] = o }
        return ordered.compactMap { byOpt[$0] }
    }

    private func inspectAndLoadCard(_ d: Drive) {
        let info: CardInfo
        do {
            info = try Recognize.inspect(d.mount)
        } catch {
            log("inspect_failed mount=\(d.mount) error=\(error)")
            enterError(t("err_title"), mapError(error), back: .insert)
            return
        }
        if info.kind == "magic" {
            log("refused_magic_card mount=\(d.mount)")
            enterError(t("refusal_magic_title"), t("refusal_magic_body"), back: .insert, drive: d, info: info)
            return
        }
        for p in info.problems where p.contains("root AppUpgrade is our installer without an armed STATE") || p.contains("multiple .ver files") {
            log("refused_card_problem mount=\(d.mount) problem=\(p)")
            enterError(t("refusal_card_title"), t("refusal_card_body"), back: .insert, drive: d, info: info)
            return
        }
        let core: Meta?
        let apps: [Meta]
        do {
            (core, apps) = try loadCatalog()
        } catch {
            log("catalog_load_failed error=\(error)")
            enterError(t("err_title"), mapError(error), back: .insert, drive: d, info: info)
            return
        }
        let draft: [String]? = locked {
            let v = draftOrderIds
            draftOrderIds = nil
            return v
        }
        let orderIds = draft ?? info.appOrder
        let hasCustom = !orderIds.isEmpty
        let options = buildAppOptions(info, core, apps, driveKindHint: d.kindHint, orderIds: orderIds)
        locked {
            selectedDrive = d
            cardInfo = info
            coreEntry = core
            appOptions = options
            selectedAppIds = Set(options.filter { $0.selectedByDefault }.map { $0.id })
            customAppOrder = hasCustom
            orderExplicit = draft != nil
            loadingCard = false
            backupDone = false
            backupPath = nil
            backupError = nil
            recomputePlan()
            state = .card
        }
        emit("state_changed", ["state": "card"])
    }

    private func recomputePlan() {
        guard let info = cardInfo else {
            plan = nil
            return
        }
        let sel = appOptions.filter { selectedAppIds.contains($0.id) }.map { $0.entry }
        let order = customAppOrder ? appOptions.filter { selectedAppIds.contains($0.id) }.map { $0.id } : nil
        plan = Planner.make(info, sel, coreEntry, action: "install", driveKindHint: selectedDrive?.kindHint, appOrder: order,
                            blockFactory: blockChoice(info))
    }

    // feature: card.app_order
    @discardableResult
    func moveApp(_ id: String, to toIndex: Int) -> Bool {
        let changed: Bool = locked {
            guard let idx = appOptions.firstIndex(where: { $0.id == id }) else { return false }
            let target = max(0, min(appOptions.count - 1, toIndex))
            if target == idx { return false }
            let item = appOptions.remove(at: idx)
            appOptions.insert(item, at: target)
            customAppOrder = true
            orderExplicit = true
            recomputePlan()
            return true
        }
        if changed {
            emit("state_changed", ["state": "card"])
        }
        return changed
    }

    // feature: card.app_order
    @discardableResult
    func resetAppOrder() -> Bool {
        let changed: Bool = locked {
            let ordered = sortAppOrder(appOptions.map { ($0.id, $0.name) }, [])
            var byOpt: [String: AppOption] = [:]
            for o in appOptions { byOpt[o.id] = o }
            let newOpts = ordered.compactMap { byOpt[$0] }
            let didChange = customAppOrder || newOpts.map { $0.id } != appOptions.map { $0.id }
            appOptions = newOpts
            customAppOrder = false
            orderExplicit = true
            recomputePlan()
            return didChange
        }
        if changed {
            emit("state_changed", ["state": "card"])
        }
        return changed
    }

    func toggleApp(_ id: String, _ selected: Bool) {
        let changed: Bool = locked {
            guard let o = appOptions.first(where: { $0.id == id }), !(selected && !o.allowed) else { return false }
            if selected { selectedAppIds.insert(id) } else { selectedAppIds.remove(id) }
            recomputePlan()
            return true
        }
        if changed {
            emit("state_changed", ["state": "card"])
        }
    }

    func setSelectedApps(_ ids: [String]) {
        locked {
            let ok = Set(appOptions.filter { $0.allowed }.map { $0.id })
            selectedAppIds = Set(ids.filter { ok.contains($0) })
            recomputePlan()
        }
        emit("state_changed", ["state": "card"])
    }

    // feature: card.summary
    func cardSummary() -> CardSummary {
        return locked {
            var s = CardSummary()
            guard let info = cardInfo else { return s }
            let kindHint = selectedDrive?.kindHint
            if info.kind == "map_card" {
                s.title = t("card_title_map")
            } else if info.kind == "apps_card" {
                s.title = kindHint == "sd" ? t("card_title_apps_sd") : kindHint == "usb" ? t("card_title_apps_usb") : t("card_title_apps_other")
            } else {
                s.title = kindHint == "sd" ? t("card_title_blank_sd") : t("card_title_blank")
            }
            s.swLine = info.cardSwVersion.map { t("card_sw_line", ["sw": $0]) } ?? t("card_sw_unknown")
            let cr = info.carReport
            if let c = cr, c.status == "installed" {
                s.carLine = t("card_car_installed", ["ver": c.launcherVersion ?? c.shellVersion ?? ""])
            } else if let c = cr, c.status == "restored" {
                s.carLine = t("card_car_restored")
            } else {
                s.carLine = t("card_car_none")
            }
            if !info.apps.isEmpty {
                let names = appNames()
                s.onCardLine = t("card_on_card_apps", ["apps": info.apps.map { names[$0] ?? $0 }.joined(separator: ", ")])
            } else {
                s.onCardLine = t("card_on_card_none")
            }
            if info.medium == "usb" { s.notes.append(Planner.nonMapMediaWarning(kindHint)) }
            if info.cardState == "disarming" { s.notes.append(t("card_interrupted_note")) }
            if info.kind == "map_card" && info.apps.isEmpty && cr?.status == "installed" {
                s.notes.append(t("card_reinstall_note"))
            }
            for n in failedSources {
                s.notes.append(t("card_source_failed", ["name": n]))
            }
            if let w = softwareWarningText() { s.notes.append(w) }
            s.spaceLine = t("card_space_line", ["need": formatBytes(plan?.requiredBytes ?? 0), "free": formatBytes(info.freeBytes)])
            if appOptions.isEmpty {
                s.blockerText = t("card_no_apps_available")
            } else if selectedAppIds.isEmpty {
                s.blockerText = t("card_select_one")
            } else if let p = plan, !p.blockers.isEmpty {
                let j = p.blockers.joined(separator: " ").lowercased()
                if j.contains("free space") {
                    s.blockerText = t("card_space_low")
                } else {
                    s.blockerText = t("refusal_card_body")
                }
            }
            s.canContinue = !selectedAppIds.isEmpty && plan != nil && plan!.blockers.isEmpty
            s.canRemove = coreEntry != nil && info.kind != "magic"
            s.updates = updateLines(info, coreEntry, appOptions)
            s.primaryText = s.updates.isEmpty ? t("btn_continue") : t("btn_update_card")
            s.customOrder = customAppOrder
            s.blockFactory = blockChoice(info)
            s.blockFactoryNote = t(blockFactoryUpdate ? "card_block_factory_on" : "card_block_factory_off")
            return s
        }
    }

    /// Display names: the sources' names, else the card's own app.json names (the caller falls back to the id).
    func appNames() -> [String: String] {
        return locked {
            var n = cardInfo?.appNames ?? [:]
            for o in appOptions { n[o.id] = o.name }
            return n
        }
    }

    private func softwareWarningText() -> String? {
        guard let info = cardInfo, let sw = info.cardSwVersion else { return nil }
        var pkgs = appOptions.filter { selectedAppIds.contains($0.id) }.map { $0.entry }
        if let p = plan, p.armAction != nil, let c = coreEntry { pkgs.append(c) }
        if pkgs.isEmpty { pkgs = appOptions.filter { $0.allowed }.map { $0.entry } }
        for p in pkgs {
            let cars = (p["cars"] as? [String]) ?? []
            if !cars.isEmpty && !cars.contains(sw) {
                return t("card_sw_warning", ["sw": sw, "tested": cars.prefix(2).joined(separator: ", ")])
            }
        }
        return nil
    }

    // MARK: install / remove

    // feature: card.eject_option
    func setEjectAfterInstall(_ enabled: Bool) {
        locked { ejectAfterInstall = enabled }
    }

    // feature: card.factory_block
    private func blockChoice(_ info: CardInfo) -> Bool? {
        return info.factoryUpdate == "none" ? nil : blockFactoryUpdate
    }

    func setBlockFactoryUpdate(_ enabled: Bool) {
        locked {
            blockFactoryUpdate = enabled
            recomputePlan()
        }
        emit("state_changed", ["state": "card"])
    }

    @discardableResult
    func startInstall(background: Bool = true) -> Bool {
        let job: (Plan, CardInfo, Meta?, Bool)? = locked {
            guard state == .card, let info = cardInfo else { return nil }
            recomputePlan()
            guard !selectedAppIds.isEmpty, let p = plan, p.blockers.isEmpty else { return nil }
            preparingAction = "install"
            progressFraction = 0.05
            progressText = t("prep_step_check")
            applyReport = nil
            doneMessage = ""
            ejectWarning = nil
            state = .preparing
            return (p, info, coreEntry, ejectAfterInstall)
        }
        guard let j = job else { return false }
        emit("state_changed", ["state": "preparing"])
        run(background: background) { self.runPrepare(j.0, j.1, j.2, ejectAfter: j.3) }
        return true
    }

    // feature: card.remove
    @discardableResult
    func startRemove(background: Bool = true) -> Bool {
        var blocked = false
        let job: (Plan, CardInfo, Meta?, Bool)? = locked {
            guard state == .card, let info = cardInfo, let core = coreEntry else { return nil }
            let p = Planner.make(info, [], core, action: "restore", appOrder: info.appOrder.isEmpty ? nil : info.appOrder,
                                 blockFactory: blockChoice(info))
            if !p.blockers.isEmpty {
                blocked = true
                return nil
            }
            preparingAction = "restore"
            progressFraction = 0.05
            progressText = t("prep_step_check")
            applyReport = nil
            doneMessage = ""
            ejectWarning = nil
            state = .preparing
            return (p, info, core, ejectAfterInstall)
        }
        if blocked {
            enterError(t("refusal_card_title"), t("refusal_card_body"), back: .card, drive: selectedDrive, info: cardInfo)
            return false
        }
        guard let j = job else { return false }
        emit("state_changed", ["state": "preparing"])
        run(background: background) { self.runPrepare(j.0, j.1, j.2, ejectAfter: j.3) }
        return true
    }

    private func setProgress(_ f: Double, _ text: String) {
        locked {
            progressFraction = max(0, min(1, f))
            progressText = text
        }
        emit("progress", ["fraction": progressFraction, "text": text])
    }

    // feature: flow.fail_safe
    /// Right before the first write: the card in the slot is still the one the plan was made for, and the plan
    /// still holds (a card can be swapped, pulled or filled while the packages download).
    private func cardStillTheSame(_ p: Plan, _ info: CardInfo, _ core: Meta?) -> Bool {
        let now: CardInfo
        do {
            now = try Recognize.inspect(info.mount)
        } catch {
            log("card_recheck_failed mount=\(info.mount) error=\(error)")
            return false
        }
        let same = now.kind == info.kind && now.medium == info.medium && now.cardState == info.cardState
            && now.action == info.action && now.apps.sorted() == info.apps.sorted() && now.cardSwVersion == info.cardSwVersion
            && now.factoryUpdate == info.factoryUpdate
        let again = Planner.make(now, p.packages, core, action: p.action, driveKindHint: selectedDrive?.kindHint)
        if !same || !again.blockers.isEmpty || again.armAction != p.armAction {
            log("card_changed mount=\(info.mount) same=\(same) blockers=\(again.blockers) arm=\(again.armAction ?? "None") planned_arm=\(p.armAction ?? "None")")
            return false
        }
        return true
    }

    private func runPrepare(_ p: Plan, _ info: CardInfo, _ core: Meta?, ejectAfter: Bool = true) {
        // feature: flow.fail_safe
        // no idle sleep while the card is written (a laptop sleeping mid-write leaves the card half done)
        let activity = ProcessInfo.processInfo.beginActivity(options: [.userInitiated, .idleSystemSleepDisabled], reason: "Writing the card")
        defer { ProcessInfo.processInfo.endActivity(activity) }
        let cache = FS.join(configDir, "cache")
        var pkgPaths: [String: String] = [:]
        var corePath: String?
        var items: [(String, Meta, Bool)] = p.packages.map { (($0["name"] as? String) ?? ($0["id"] as! String), $0, false) }
        if p.armAction != nil, let c = core {
            items.append(((c["name"] as? String) ?? "G80 Core", c, true))
        }
        let total = Double(max(1, items.count))
        for (i, (name, e, isCore)) in items.enumerated() {
            setProgress(0.05 + 0.35 * (Double(i) / total), t("prep_step_download", ["name": name]))
            let key = "\(e["id"] ?? "")\u{0}\(e["version"] ?? "")"
            let ldir: String? = locked { pkgLocalDirs[key] ?? nil }
            do {
                let path = try Download.get(e, cacheDir: cache, localDir: ldir)
                if isCore { corePath = path } else { pkgPaths[e["id"] as! String] = path }
            } catch {
                log("download_failed id=\(e["id"] ?? "") error=\(error)")
                enterError(t("err_title"), mapError(error, pkgName: name), back: .card, drive: selectedDrive, info: info)
                return
            }
        }
        setProgress(0.45, t("prep_step_check"))
        do {
            for path in Array(pkgPaths.values) + (corePath.map { [$0] } ?? []) {
                _ = try Package.check(path)
            }
        } catch {
            log("package_check_failed error=\(error)")
            enterError(t("err_title"), mapError(error), back: .card, drive: selectedDrive, info: info)
            return
        }
        if !cardStillTheSame(p, info, core) {
            enterError(t("err_title"), t("err_drive"), back: .insert, drive: selectedDrive, info: info)
            return
        }
        let report: ApplyReport
        do {
            report = try Applier.apply(p, mount: info.mount, pkgPaths: pkgPaths, corePath: corePath, progress: { stage, cur, tot in
                if stage == "prepare" || stage == "install" {
                    self.setProgress(0.55, t("prep_step_write"))
                } else if stage == "verify" {
                    self.setProgress(0.70 + 0.22 * (Double(cur) / Double(max(1, tot))), t("prep_step_verify"))
                }
            }, configDir: configDir)
        } catch {
            log("apply_failed mount=\(info.mount) error=\(error)")
            enterError(t("err_title"), mapError(error), back: .card, drive: selectedDrive, info: info)
            return
        }
        var warn: String?
        if ejectAfter {
            setProgress(0.95, t("prep_step_eject"))
            do {
                try ejectFn(info.mount)
            } catch {
                log("eject_failed mount=\(info.mount) error=\(error)")
                warn = t("done_eject_warning")
            }
        } else {
            log("eject_skipped mount=\(info.mount)")
        }
        // feature: flow.done
        // What the car will do with this card: an armed card brings up the update offer (also one armed by an
        // earlier run and not armed again now); any other card just carries apps.
        var msg = report.state.state == "armed" ? t("done_update_needed") : t("done_no_update")
        if p.blockFactory == false { msg += "\n\n" + t("done_factory_open") }
        locked {
            applyReport = report
            doneMessage = msg
            ejectWarning = warn
            progressFraction = 1
            state = .done
        }
        emit("state_changed", ["state": "done"])
    }

    // MARK: backup

    // feature: card.backup
    func defaultBackupDir() -> String {
        let base = FS.join(NSHomeDirectory(), "Documents")
        let name = "G80 card backup \(todayFn())"
        var cand = FS.join(base, name)
        var n = 2
        while FS.exists(cand), !((try? FS.listdir(cand)) ?? []).isEmpty {
            cand = FS.join(base, "\(name) (\(n))")
            n += 1
        }
        return cand
    }

    func openBackup() {
        if cardInfo == nil || isBusy() { return }
        locked {
            backupError = nil
            backupProgressText = ""
            backupProgressFraction = 0
            state = .backup
        }
        emit("state_changed", ["state": "backup"])
    }

    @discardableResult
    func startBackup(_ target: String, background: Bool = true) -> Bool {
        var refused = false
        let job: (String, String)? = locked {
            guard let info = cardInfo, !backupInProgress else { return nil }
            let card = FS.resolve(info.mount)
            let dst = FS.resolve((target as NSString).expandingTildeInPath)
            if dst == card || dst.hasPrefix(card + "/") {
                backupError = t("backup_err_inside_card")
                refused = true
                return nil
            }
            backupError = nil
            backupDone = false
            backupInProgress = true
            backupProgressFraction = 0
            backupProgressText = t("backup_progress", ["done": "0", "total": "0"])
            return (card, dst)
        }
        if refused {
            emit("error", ["message": backupError ?? ""])
            return false
        }
        guard let j = job else { return false }
        emit("progress", ["fraction": 0.0, "text": backupProgressText])
        run(background: background) { self.runBackup(j.0, j.1) }
        return true
    }

    private func runBackup(_ card: String, _ dst: String) {
        let activity = ProcessInfo.processInfo.beginActivity(options: [.userInitiated, .idleSystemSleepDisabled], reason: "Backing up the card")
        defer { ProcessInfo.processInfo.endActivity(activity) }
        do {
            var relDirs: [String] = []
            var files: [(String, String)] = []
            try FS.walk(card) { dir, dirs, names in
                let rel = dir == card ? "" : String(dir.dropFirst(card.count + 1))
                relDirs.append(rel)
                for n in names {
                    let full = FS.join(dir, n)
                    if FS.isRegularNoFollow(full) {
                        files.append((full, rel.isEmpty ? n : rel + "/" + n))
                    }
                }
                return dirs
            }
            try FS.mkdirs(dst)
            for r in relDirs where !r.isEmpty {
                try FS.mkdirs(FS.join(dst, r))
            }
            for (i, (src, rel)) in files.enumerated() {
                let to = FS.join(dst, rel)
                try copyWithStat(src, to)
                let msg = t("backup_progress", ["done": "\(i + 1)", "total": "\(files.count)"])
                let f = Double(i + 1) / Double(max(1, files.count))
                locked {
                    backupProgressFraction = f
                    backupProgressText = msg
                }
                emit("progress", ["fraction": f, "text": msg])
            }
            log("backup_complete src=\(card) dst=\(dst) files=\(files.count)")
            locked {
                backupInProgress = false
                backupDone = true
                backupPath = dst
                backupCount = files.count
                backupProgressFraction = 1
                backupProgressText = t("backup_done", ["count": "\(files.count)"])
            }
            emit("backup_done", ["path": dst, "count": files.count])
        } catch {
            log("backup_failed src=\(card) dst=\(dst) error=\(error)")
            locked {
                backupInProgress = false
                backupError = t("backup_err_failed")
            }
            emit("error", ["message": backupError ?? ""])
        }
    }

    /// copy bytes in chunks, then mode and times (shutil.copystat).
    private func copyWithStat(_ src: String, _ dst: String) throws {
        guard let inH = FileHandle(forReadingAtPath: src) else {
            throw POSIXFailure(op: "open", path: src, code: errno)
        }
        defer { inH.closeFile() }
        FileManager.default.createFile(atPath: dst, contents: nil, attributes: nil)
        guard let outH = FileHandle(forWritingAtPath: dst) else {
            throw POSIXFailure(op: "open", path: dst, code: errno)
        }
        while true {
            let chunk = inH.readData(ofLength: 256 * 1024)
            if chunk.isEmpty { break }
            outH.write(chunk)
        }
        outH.synchronizeFile()
        outH.closeFile()
        // feature: card.copy_first
        // a backup that does not read back the same as the card is no backup
        if try Hash.sha256File(dst) != Hash.sha256File(src) {
            throw ReadBackError(path: dst, what: "is not the same as \(src)")
        }
        var st = stat()
        if lstat(src, &st) == 0 {
            chmod(dst, st.st_mode & 0o7777)
            var times = [timespec](repeating: timespec(), count: 2)
            times[0] = st.st_atimespec
            times[1] = st.st_mtimespec
            utimensat(AT_FDCWD, dst, &times, 0)
        }
    }

    // MARK: sources

    // feature: sources.screen
    func openSources(background: Bool = true) {
        if isBusy() { return }
        locked {
            if state != .sources { returnFromSources = state }
            sourcesList = Sources.list(configDir)
            pendingSource = nil
            sourceError = nil
            sourceStatus = nil
            sourceChecking = false
            sourcesDirty = false
            listedSources = nil
            listedLoading = true
            sourceFromList = false
            state = .sources
        }
        emit("state_changed", ["state": "sources"])
        run(background: background) { self.loadListedSources() }
    }

    // feature: sources.third_party
    /// The list of third-party sources. Not getting it stops nothing: the screen says so.
    private func loadListedSources() {
        var listed: [ListedSource]?
        do {
            listed = try Sources.fetchListed(overrideSource)
        } catch {
            log("listed_sources_failed error=\(error)")
        }
        let show: Bool = locked {
            listedSources = listed
            listedLoading = false
            return state == .sources
        }
        if show { emit("listed_sources") }
    }

    func isSourceOn(_ url: String) -> Bool {
        return sourcesList.contains { Sources.key($0.url) == Sources.key(url) }
    }

    /// Turn on, first step: the source checked against the key in the list, then the owner confirms.
    func previewListedSource(_ s: ListedSource, background: Bool = true) {
        previewSource(s.url, pubkey: s.pubkeyText, background: background, listed: s)
    }

    func previewSource(_ raw0: String, pubkey: String? = nil, background: Bool = true, listed: ListedSource? = nil) {
        let raw = raw0.trimmingCharacters(in: .whitespacesAndNewlines)
        if raw.isEmpty {
            locked { sourceError = t("err_source_fetch") }
            emit("error", ["message": sourceError ?? ""])
            return
        }
        locked {
            sourceFromList = listed != nil
            sourceChecking = true
            sourceError = nil
            sourceStatus = t("sources_checking")
            pendingSource = nil
        }
        emit("state_changed", ["state": "sources"])
        run(background: background) { self.runPreviewSource(raw, pubkey, listed) }
    }

    private func runPreviewSource(_ raw: String, _ pubkey: String?, _ listed: ListedSource?) {
        do {
            let norm = Sources.normalize(raw)
            if Sources.isDefault(norm) {
                throw SourceError("already default source")
            }
            let pub = try pubkey ?? Sources.discoverPubkey(norm)
            let pk = try Minisign.parsePubkey(pub)
            let parsed = try Sources.fetch(source: nil, url: norm, configDir: configDir, pubkey: pub, allowTofu: true, pinOnTofu: false)
            let preview = SourcePreview(url: norm, name: listed?.name ?? (parsed["name"] as? String) ?? norm, keyId: pk.keyIdHex,
                                        pubkeyText: pub, trustWarning: t(listed != nil ? "sources_third_warning" : "sources_trust_warning"))
            locked {
                sourceChecking = false
                pendingSource = preview
                sourceStatus = nil
                sourceError = nil
            }
            emit("source_preview", [:])
        } catch {
            log("preview_source_failed url=\(raw) error=\(error)")
            locked {
                sourceChecking = false
                sourceStatus = nil
                pendingSource = nil
                sourceError = mapError(error)
            }
            emit("error", ["message": sourceError ?? ""])
        }
    }

    @discardableResult
    func confirmAddSource(trusted: Bool) -> Bool {
        let preview: SourcePreview? = locked {
            if !trusted {
                sourceError = t("sources_need_trust")
                return nil
            }
            if pendingSource == nil {
                sourceError = t("err_source_fetch")
            }
            return pendingSource
        }
        guard let p = preview else {
            emit("error", ["message": sourceError ?? ""])
            return false
        }
        do {
            let added = try Sources.add(p.url, pubkey: p.pubkeyText, name: p.name, configDir: configDir)
            locked {
                sourcesList = Sources.list(configDir)
                pendingSource = nil
                sourceError = nil
                sourceStatus = t("sources_added_ok", ["name": added.name])
                sourcesDirty = true
            }
            emit("source_added", ["name": added.name])
            return true
        } catch {
            log("add_source_failed url=\(p.url) error=\(error)")
            locked { sourceError = mapError(error) }
            emit("error", ["message": sourceError ?? ""])
            return false
        }
    }

    @discardableResult
    func removeConfiguredSource(_ url: String) -> Bool {
        do {
            let removed = try Sources.remove(url, configDir: configDir)
            locked {
                sourcesList = Sources.list(configDir)
                sourceError = nil
                if removed { sourcesDirty = true }
            }
            emit("state_changed", ["state": "sources"])
            return removed
        } catch {
            log("remove_source_failed url=\(url) error=\(error)")
            locked { sourceError = mapError(error) }
            emit("error", ["message": sourceError ?? ""])
            return false
        }
    }

    func backFromSources(background: Bool = true) {
        let (target, dirty, drive): (FlowState, Bool, Drive?) = locked {
            let r = (returnFromSources, sourcesDirty, selectedDrive)
            sourcesDirty = false
            pendingSource = nil
            sourceError = nil
            sourceStatus = nil
            return r
        }
        if target == .card, let d = drive, dirty {
            locked {
                if orderExplicit {
                    draftOrderIds = customAppOrder ? appOptions.map { $0.id } : []
                } else {
                    draftOrderIds = nil
                }
                loadingCard = true
            }
            run(background: background) { self.inspectAndLoadCard(d) }
        } else {
            locked { state = target }
            emit("state_changed", ["state": target.rawValue])
        }
    }

    // MARK: errors and the report

    private func enterError(_ title: String, _ message: String, back: FlowState, drive: Drive? = nil, info: CardInfo? = nil) {
        locked {
            loadingCard = false
            errorTitle = title
            errorMessage = message
            errorBackState = back
            canSaveReport = true
            if let d = drive { selectedDrive = d }
            if let i = info { cardInfo = i }
            state = .error
        }
        emit("state_changed", ["state": "error"])
    }

    /// _map_exception_message: internal errors to plain words.
    // feature: flow.errors
    func mapError(_ e: Error, pkgName: String = "") -> String {
        let low = "\(e)".lowercased()
        switch e {
        case is SourceError, is MinisignError, is IndexError:
            if low.contains("newer installer") || low.contains("format") { return t("err_source_newer") }
            if low.contains("no public key") { return t("err_source_nokey") }
            if low.contains("verification failed") || low.contains("invalid public key") || low.contains("key") { return t("err_source_verify") }
            return t("err_source_fetch")
        case is DownloadError:
            return t("err_download", ["name": pkgName.isEmpty ? "the app" : pkgName])
        case is ApplyError:
            return low.contains("verification failed") ? t("err_verify") : t("err_write")
        case is DriveError:
            return t("err_drive")
        default:
            return t("err_generic")
        }
    }

    func defaultReportPath() -> String {
        return FS.join(NSHomeDirectory(), "Documents", "G80-Apps-report-\(todayFn()).zip")
    }

    // feature: report.zip
    @discardableResult
    func saveReport(_ out: String) throws -> String {
        let target = (out as NSString).expandingTildeInPath
        try FS.mkdirs(FS.dirname(target))
        let mount = cardInfo?.mount ?? selectedDrive?.mount
        let w = ZipWriter()
        let logPath = InstallerLog.path(configDir)
        let logDir = FS.dirname(logPath)
        if FS.isDir(logDir) {
            for n in sortedByCodePoint(((try? FS.listdir(logDir)) ?? []).filter { $0.hasPrefix("installer.log") }) {
                let p = FS.join(logDir, n)
                if FS.isFile(p) {
                    let st = ZipWriter.dosStamp((try? FileManager.default.attributesOfItem(atPath: p)[.modificationDate] as? Date) ?? Date())
                    w.add("installer_log/\(n)", try FS.readData(p), mode: 0o100644, dosTime: st.time, dosDate: st.date)
                }
            }
        }
        if let m = mount, FS.isDir(FS.join(m, "g80probe")) {
            try FS.walk(FS.join(m, "g80probe")) { dir, dirs, files in
                for f in files {
                    let p = FS.join(dir, f)
                    if FS.isFile(p) {
                        let st = ZipWriter.dosStamp((try? FileManager.default.attributesOfItem(atPath: p)[.modificationDate] as? Date) ?? Date())
                        w.add(String(p.dropFirst(m.count + 1)), try FS.readData(p), mode: 0o100644, dosTime: st.time, dosDate: st.date)
                    }
                }
                return dirs
            }
        }
        try FS.writePlain(target, w.finish(), mode: 0o644)
        log("report_saved path=\(target)")
        emit("report_saved", ["path": target])
        return target
    }

    // MARK: screenshots

    /// Puts the preparing screen up with a given step, for the screenshot tour only.
    func showcasePreparing(_ fraction: Double, _ text: String) {
        locked {
            preparingAction = "install"
            progressFraction = fraction
            progressText = text
            state = .preparing
        }
        emit("state_changed", ["state": "preparing"])
    }

    /// Leaves the showcase preparing screen for the card screen again (screenshot tour only).
    func showcaseBackToCard() {
        locked { state = .card }
        emit("state_changed", ["state": "card"])
    }
}
