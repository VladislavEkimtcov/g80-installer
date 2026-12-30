// The one window: renders Flow.state as the reference's Tk screens do (same texts, order and sizes),
// with AppKit controls. Big type throughout: title 24 pt, headings 20 pt, body and buttons 18 pt.
import AppKit

final class FlippedView: NSView {
    override var isFlipped: Bool { return true }
}

// feature: ui.screens
final class MainWindowController: NSWindowController, NSWindowDelegate {
    let flow: Flow
    private let content = NSView()
    private var bodyStack = NSStackView()
    private var bottomBar = NSStackView()
    private var footer = NSTextField(labelWithString: "")
    private var primaryButton: NSButton?
    private var renderedState: FlowState?

    // live widgets updated without a full render
    private var insertArea: NSStackView?
    private var prepBar: NSProgressIndicator?
    private var prepLabel: NSTextField?
    private var backupBar: NSProgressIndicator?
    private var backupLabel: NSTextField?
    private var backupField: NSTextField?
    private var sourceField: NSTextField?
    private var trustBox: NSButton?
    private var addSourceButton: NSButton?
    private var reportStatus: NSTextField?
    private var pollTimer: Timer?
    private var backupDirText: String

    // feature: ui.big_type
    static let titleFont = NSFont.boldSystemFont(ofSize: 24)
    static let headingFont = NSFont.boldSystemFont(ofSize: 20)
    static let bodyFont = NSFont.systemFont(ofSize: 18)
    static let bodyBoldFont = NSFont.boldSystemFont(ofSize: 18)
    static let buttonFont = NSFont.systemFont(ofSize: 18)
    static let primaryFont = NSFont.boldSystemFont(ofSize: 18)

    init(flow: Flow) {
        self.flow = flow
        backupDirText = flow.defaultBackupDir()
        let w = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 940, height: 680),
                         styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        w.title = t("app_title")
        w.minSize = NSSize(width: 900, height: 650)
        w.center()
        super.init(window: w)
        w.delegate = self
        buildFrame()
        flow.onEvent = { [weak self] ev in
            DispatchQueue.main.async { self?.handle(ev) }
        }
        render()
        pollTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
            guard let s = self else { return }
            if s.flow.state == .insert && !s.flow.loadingCard {
                s.flow.pollDrives(background: true)
            }
        }
    }

    required init?(coder: NSCoder) {
        fatalError("not used")
    }

    // MARK: frame

    private func buildFrame() {
        guard let w = window else { return }
        w.contentView = content

        let scroll = NSScrollView()
        scroll.translatesAutoresizingMaskIntoConstraints = false
        scroll.hasVerticalScroller = true
        scroll.autohidesScrollers = true
        scroll.drawsBackground = false
        scroll.borderType = .noBorder
        let doc = FlippedView()
        doc.translatesAutoresizingMaskIntoConstraints = false
        scroll.documentView = doc
        bodyStack.orientation = .vertical
        bodyStack.alignment = .leading
        bodyStack.spacing = 0
        bodyStack.translatesAutoresizingMaskIntoConstraints = false
        doc.addSubview(bodyStack)

        let sep = NSBox()
        sep.boxType = .separator
        sep.translatesAutoresizingMaskIntoConstraints = false

        bottomBar.orientation = .horizontal
        bottomBar.alignment = .centerY
        bottomBar.spacing = 12
        bottomBar.translatesAutoresizingMaskIntoConstraints = false

        footer.font = NSFont.systemFont(ofSize: 12)
        footer.textColor = .secondaryLabelColor
        footer.alignment = .right
        footer.translatesAutoresizingMaskIntoConstraints = false

        for st in [bodyStack, bottomBar] {
            st.setHuggingPriority(.defaultLow, for: .horizontal)
            st.setHuggingPriority(.defaultLow, for: .vertical)
        }
        content.addSubview(scroll)
        content.addSubview(sep)
        content.addSubview(bottomBar)
        content.addSubview(footer)

        NSLayoutConstraint.activate([
            scroll.topAnchor.constraint(equalTo: content.topAnchor, constant: 28),
            scroll.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 36),
            scroll.trailingAnchor.constraint(equalTo: content.trailingAnchor, constant: -24),
            scroll.bottomAnchor.constraint(equalTo: sep.topAnchor, constant: -12),

            doc.leadingAnchor.constraint(equalTo: scroll.contentView.leadingAnchor),
            doc.trailingAnchor.constraint(equalTo: scroll.contentView.trailingAnchor),
            doc.topAnchor.constraint(equalTo: scroll.contentView.topAnchor),
            bodyStack.leadingAnchor.constraint(equalTo: doc.leadingAnchor),
            bodyStack.trailingAnchor.constraint(equalTo: doc.trailingAnchor, constant: -12),
            bodyStack.topAnchor.constraint(equalTo: doc.topAnchor),
            bodyStack.bottomAnchor.constraint(equalTo: doc.bottomAnchor, constant: -8),

            sep.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 36),
            sep.trailingAnchor.constraint(equalTo: content.trailingAnchor, constant: -36),
            sep.bottomAnchor.constraint(equalTo: bottomBar.topAnchor, constant: -16),

            bottomBar.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 36),
            bottomBar.trailingAnchor.constraint(equalTo: content.trailingAnchor, constant: -36),
            bottomBar.bottomAnchor.constraint(equalTo: footer.topAnchor, constant: -8),
            bottomBar.heightAnchor.constraint(greaterThanOrEqualToConstant: 44),

            footer.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 36),
            footer.trailingAnchor.constraint(equalTo: content.trailingAnchor, constant: -36),
            footer.bottomAnchor.constraint(equalTo: content.bottomAnchor, constant: -10),
            content.widthAnchor.constraint(greaterThanOrEqualToConstant: 900),
            content.heightAnchor.constraint(greaterThanOrEqualToConstant: 650 - 28),
        ])
    }

    /// The screenshot tour shows a neutral folder instead of the developer's home.
    func showcaseBackupFolder(_ path: String) {
        backupDirText = path
    }

    func setFooter(_ text: String?) {
        footer.stringValue = text ?? ""
    }

    // MARK: widgets

    @discardableResult
    private func label(_ text: String, _ font: NSFont = bodyFont, top: CGFloat = 0, bottom: CGFloat = 10,
                       indent: CGFloat = 0, into stack: NSStackView? = nil) -> NSTextField {
        let l = NSTextField(wrappingLabelWithString: text)
        l.font = font
        l.isSelectable = false
        l.translatesAutoresizingMaskIntoConstraints = false
        let s = stack ?? bodyStack
        addSpacer(top, s)
        s.addArrangedSubview(l)
        l.leadingAnchor.constraint(equalTo: s.leadingAnchor, constant: indent).isActive = true
        l.trailingAnchor.constraint(lessThanOrEqualTo: s.trailingAnchor).isActive = true
        l.widthAnchor.constraint(equalTo: s.widthAnchor, constant: -indent).isActive = true
        addSpacer(bottom, s)
        return l
    }

    private func addSpacer(_ h: CGFloat, _ s: NSStackView) {
        if h <= 0 { return }
        let v = NSView()
        v.translatesAutoresizingMaskIntoConstraints = false
        v.heightAnchor.constraint(equalToConstant: h).isActive = true
        s.addArrangedSubview(v)
    }

    private func button(_ title: String, primary: Bool = false, action: @escaping () -> Void) -> NSButton {
        let b = ClosureButton(title: title, action: action)
        b.font = primary ? MainWindowController.primaryFont : MainWindowController.buttonFont
        b.bezelStyle = .rounded
        if #available(macOS 11.0, *) {
            b.controlSize = .large
        }
        b.setContentHuggingPriority(.defaultHigh, for: .horizontal)
        if primary {
            b.keyEquivalent = "\r"
            primaryButton = b
        }
        return b
    }

    private func progressBar(_ value: Double, indeterminate: Bool = false) -> NSProgressIndicator {
        let p = NSProgressIndicator()
        p.style = .bar
        p.isIndeterminate = indeterminate
        p.minValue = 0
        p.maxValue = 100
        p.doubleValue = value * 100
        p.controlSize = .regular
        p.translatesAutoresizingMaskIntoConstraints = false
        if indeterminate {
            p.startAnimation(nil)
        }
        return p
    }

    private func addFull(_ v: NSView, _ s: NSStackView? = nil, top: CGFloat = 0, bottom: CGFloat = 0) {
        let st = s ?? bodyStack
        addSpacer(top, st)
        st.addArrangedSubview(v)
        v.widthAnchor.constraint(equalTo: st.widthAnchor).isActive = true
        addSpacer(bottom, st)
    }

    private func row(_ views: [NSView], spacing: CGFloat = 10) -> NSStackView {
        let r = NSStackView(views: views)
        r.orientation = .horizontal
        r.spacing = spacing
        r.alignment = .centerY
        r.translatesAutoresizingMaskIntoConstraints = false
        r.setHuggingPriority(.defaultLow, for: .horizontal)
        return r
    }

    private func bottom(back: (String, () -> Void)?, extras: [(String, () -> Void)] = [],
                        rightExtras: [NSView] = [], primary: (String, Bool, () -> Void)?) {
        for v in bottomBar.arrangedSubviews {
            bottomBar.removeArrangedSubview(v)
            v.removeFromSuperview()
        }
        if let b = back {
            bottomBar.addArrangedSubview(button(b.0, action: b.1))
        }
        for e in extras {
            bottomBar.addArrangedSubview(button(e.0, action: e.1))
        }
        let spacer = NSView()
        spacer.setContentHuggingPriority(.defaultLow, for: .horizontal)
        bottomBar.addArrangedSubview(spacer)
        for v in rightExtras {
            bottomBar.addArrangedSubview(v)
        }
        if let p = primary {
            let b = button(p.0, primary: true, action: p.2)
            b.isEnabled = p.1
            bottomBar.addArrangedSubview(b)
        }
    }

    // MARK: events

    private func handle(_ ev: FlowEvent) {
        switch ev.kind {
        case "state_changed", "source_preview", "listed_sources", "source_added", "backup_done", "error":
            render()
        case "drives_updated":
            if flow.state == .insert { refreshInsert() }
        case "progress":
            if flow.state == .preparing {
                prepBar?.doubleValue = flow.progressFraction * 100
                prepLabel?.stringValue = flow.progressText
            } else if flow.state == .backup {
                backupBar?.doubleValue = flow.backupProgressFraction * 100
                backupLabel?.stringValue = flow.backupError ?? flow.backupProgressText
            }
        case "report_saved":
            reportStatus?.stringValue = t("report_saved", ["path": "\(ev.data["path"] ?? "")"])
        default:
            break
        }
    }

    func render() {
        for v in bodyStack.arrangedSubviews {
            bodyStack.removeArrangedSubview(v)
            v.removeFromSuperview()
        }
        primaryButton = nil
        insertArea = nil
        prepBar = nil
        prepLabel = nil
        backupBar = nil
        backupLabel = nil
        reportStatus = nil
        renderedState = flow.state
        switch flow.state {
        case .welcome: renderWelcome()
        case .insert: renderInsert()
        case .card: renderCard()
        case .backup: renderBackup()
        case .sources: renderSources()
        case .preparing: renderPreparing()
        case .done: renderDone()
        case .error: renderError()
        }
        if let p = primaryButton, p.isEnabled {
            window?.makeFirstResponder(p)
        }
        window?.contentView?.layoutSubtreeIfNeeded()
    }

    // MARK: screens

    private func renderWelcome() {
        bottom(back: nil, extras: [(t("btn_sources"), { [weak self] in self?.flow.openSources() })],
               primary: (t("btn_next"), true, { [weak self] in self?.flow.nextFromWelcome(background: true) }))
        label(t("welcome_title"), MainWindowController.titleFont, top: 12, bottom: 20)
        label(t("welcome_body"), bottom: 16)
        label(t("welcome_hint"), bottom: 16)
    }

    private func renderInsert() {
        bottom(back: (t("btn_back"), { [weak self] in self?.flow.back() }), primary: nil)
        label(t("insert_title"), MainWindowController.titleFont, top: 8, bottom: 16)
        label(t("insert_body"), bottom: 20)
        let area = NSStackView()
        area.orientation = .vertical
        area.alignment = .leading
        area.spacing = 0
        area.translatesAutoresizingMaskIntoConstraints = false
        area.setHuggingPriority(.defaultLow, for: .horizontal)
        addFull(area)
        insertArea = area
        refreshInsert()
    }

    private func refreshInsert() {
        guard let area = insertArea else { return }
        for v in area.arrangedSubviews {
            area.removeArrangedSubview(v)
            v.removeFromSuperview()
        }
        if flow.loadingCard {
            label(t("insert_loading"), MainWindowController.bodyBoldFont, top: 12, bottom: 12, into: area)
            addFull(progressBar(0, indeterminate: true), area, top: 8, bottom: 12)
            return
        }
        let drives = flow.drives
        if drives.isEmpty {
            label(t("insert_waiting"), MainWindowController.bodyBoldFont, top: 12, bottom: 12, into: area)
            return
        }
        label(t(drives.count == 1 ? "insert_found_one" : "insert_pick_many"), MainWindowController.bodyBoldFont, top: 4, bottom: 14, into: area)
        for d in drives {
            let kind = d.kindHint == "sd" ? t("drive_kind_sd") : t("drive_kind_usb")
            let name = d.label.isEmpty ? FS.basename(d.mount) : d.label
            let b = button(t("insert_drive_btn", ["label": name, "kind": kind, "size": formatBytes(d.sizeBytes)]),
                           primary: drives.count == 1) { [weak self] in
                self?.flow.selectDrive(d, background: true)
            }
            b.alignment = .left
            b.setContentHuggingPriority(.defaultLow, for: .horizontal)
            addFull(b, area, bottom: 12)
        }
    }

    private func renderCard() {
        let s = flow.cardSummary()
        // feature: card.eject_option
        let ejectBox = ClosureButton(checkboxWithTitle: t("card_eject_after_install")) { [weak self] sender in
            self?.flow.setEjectAfterInstall(sender.state == .on)
        }
        ejectBox.font = MainWindowController.bodyFont
        ejectBox.state = flow.ejectAfterInstall ? .on : .off
        ejectBox.setContentHuggingPriority(.defaultHigh, for: .horizontal)
        bottom(back: (t("btn_back"), { [weak self] in self?.flow.back() }),
               rightExtras: [ejectBox],
               primary: (s.primaryText.isEmpty ? t("btn_continue") : s.primaryText, s.canContinue,
                         { [weak self] in self?.flow.startInstall(background: true) }))
        label(s.title, MainWindowController.titleFont, bottom: 12)
        label(s.swLine, bottom: 4)
        label(s.carLine, bottom: 4)
        label(s.onCardLine, bottom: 12)
        for n in s.notes {
            label(n, MainWindowController.bodyBoldFont, bottom: 10)
        }
        if !s.updates.isEmpty {
            label(t("card_updates_heading"), MainWindowController.headingFont, top: 4, bottom: 6)
            for line in s.updates {
                label(line, MainWindowController.bodyBoldFont, bottom: 4, indent: 20)
            }
            label(t("card_updates_nudge"), top: 4, bottom: 12)
        }
        label(t("card_apps_heading"), MainWindowController.headingFont, top: 8, bottom: 8)
        for o in flow.appOptions {
            let text = o.isUpdate
                ? t("card_app_row_update", ["name": o.name, "old": o.installedVersion ?? "", "version": o.version, "size": formatBytes(o.sizeBytes)])
                : t("card_app_row", ["name": o.name, "version": o.version, "size": formatBytes(o.sizeBytes)])
            let cb = ClosureButton(checkboxWithTitle: text) { [weak self] sender in
                self?.flow.toggleApp(o.id, sender.state == .on)
            }
            cb.font = MainWindowController.bodyFont
            cb.state = flow.selectedAppIds.contains(o.id) ? .on : .off
            cb.isEnabled = o.allowed
            cb.translatesAutoresizingMaskIntoConstraints = false
            addSpacer(6, bodyStack)
            bodyStack.addArrangedSubview(cb)
            addSpacer(6, bodyStack)
            if let from = o.sourceName {
                label(t("card_app_from", ["source": from]), bottom: 6, indent: 28)
            }
            if !o.allowed, let r = o.reason {
                label(r, bottom: 8, indent: 28)
            }
        }
        label(s.spaceLine, top: 12, bottom: 6)
        if let b = s.blockerText {
            label(b, MainWindowController.bodyBoldFont, bottom: 10)
        }
        var links: [NSView] = [button(t("card_link_backup")) { [weak self] in self?.flow.openBackup() }]
        if s.canRemove {
            links.append(button(t("card_link_remove")) { [weak self] in self?.confirmRemove() })
        }
        links.append(button(t("btn_sources")) { [weak self] in self?.flow.openSources() })
        addSpacer(12, bodyStack)
        bodyStack.addArrangedSubview(row(links))
    }

    private func confirmRemove() {
        guard let w = window else { return }
        let a = NSAlert()
        a.messageText = t("card_remove_confirm_title")
        a.informativeText = t("card_remove_confirm_body")
        a.addButton(withTitle: "Yes")
        a.addButton(withTitle: "No")
        a.beginSheetModal(for: w) { [weak self] r in
            if r == .alertFirstButtonReturn {
                self?.flow.startRemove(background: true)
            }
        }
    }

    private func renderBackup() {
        let busy = flow.backupInProgress
        var backItem: (String, () -> Void)?
        if !busy {
            backItem = (t("btn_back"), { [weak self] in self?.flow.back() })
        }
        bottom(back: backItem,
               primary: (t("btn_start_backup"), !busy, { [weak self] in
                   guard let s = self else { return }
                   s.backupDirText = s.backupField?.stringValue ?? s.backupDirText
                   s.flow.startBackup(s.backupDirText, background: true)
               }))
        label(t("backup_title"), MainWindowController.titleFont, top: 4, bottom: 12)
        label(t("backup_body"), bottom: 16)
        label(t("backup_folder_label"), MainWindowController.bodyBoldFont, bottom: 6)
        let field = NSTextField(string: backupDirText)
        field.font = MainWindowController.bodyFont
        field.isEnabled = !busy
        field.translatesAutoresizingMaskIntoConstraints = false
        backupField = field
        let choose = button(t("btn_choose_folder")) { [weak self] in self?.chooseBackupFolder() }
        choose.isEnabled = !busy
        let r = row([field, choose])
        field.setContentHuggingPriority(.defaultLow, for: .horizontal)
        addFull(r, bottom: 14)
        let bar = progressBar(flow.backupProgressFraction)
        addFull(bar, top: 10, bottom: 10)
        backupBar = bar
        let status = flow.backupError ?? flow.backupProgressText
        backupLabel = label(status, flow.backupError != nil ? MainWindowController.bodyBoldFont : MainWindowController.bodyFont)
    }

    private func chooseBackupFolder() {
        guard let w = window else { return }
        let p = NSOpenPanel()
        p.canChooseDirectories = true
        p.canChooseFiles = false
        p.canCreateDirectories = true
        p.directoryURL = URL(fileURLWithPath: FS.join(NSHomeDirectory(), "Documents"))
        p.message = t("backup_title")
        p.beginSheetModal(for: w) { [weak self] r in
            if r == .OK, let u = p.url {
                self?.backupDirText = u.path
                self?.backupField?.stringValue = u.path
            }
        }
    }

    private func renderSources() {
        bottom(back: (t("btn_back"), { [weak self] in self?.flow.back() }), primary: nil)
        label(t("sources_title"), MainWindowController.titleFont, bottom: 10)
        label(t("sources_body"), bottom: 10)
        for src in flow.sourcesList {
            let tag = src.isDefault ? " " + t("sources_default_tag") : ""
            let l = NSTextField(wrappingLabelWithString: "\(src.name)\(tag) — \(src.url)")
            l.font = MainWindowController.bodyFont
            l.translatesAutoresizingMaskIntoConstraints = false
            l.setContentHuggingPriority(.defaultLow, for: .horizontal)
            l.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
            var views: [NSView] = [l]
            if !src.isDefault {
                let url = src.url
                views.append(button(t("btn_remove_source")) { [weak self] in _ = self?.flow.removeConfiguredSource(url) })
            }
            addFull(row(views), top: 4, bottom: 6)
        }
        separator()
        renderThirdParty()
        separator()
        label(t("sources_add_heading"), MainWindowController.headingFont, bottom: 8)
        label(t("sources_url_hint"), bottom: 6)
        let field = NSTextField(string: sourceField?.stringValue ?? "")
        field.font = MainWindowController.bodyFont
        field.translatesAutoresizingMaskIntoConstraints = false
        field.setContentHuggingPriority(.defaultLow, for: .horizontal)
        sourceField = field
        let browse = button(t("btn_browse_folder")) { [weak self] in self?.browseSourceFolder() }
        let pending = flow.pendingSource
        let check = button(t("btn_check_source"), primary: pending == nil) { [weak self] in
            guard let s = self else { return }
            s.flow.previewSource(s.sourceField?.stringValue ?? "", background: true)
        }
        check.isEnabled = !flow.sourceChecking
        addFull(row([field, browse, check]), bottom: 10)
        if !flow.sourceFromList { renderSourceCheck() }
    }

    private func separator() {
        let sep = NSBox()
        sep.boxType = .separator
        sep.translatesAutoresizingMaskIntoConstraints = false
        addFull(sep, top: 14, bottom: 12)
    }

    // feature: sources.third_party
    private func renderThirdParty() {
        label(t("sources_third_heading"), MainWindowController.headingFont, bottom: 8)
        label(t("sources_third_body"), bottom: 10)
        let listed = flow.listedSources
        if listed?.isEmpty ?? true {
            label(t(flow.listedLoading ? "sources_third_loading" : listed == nil ? "sources_third_failed" : "sources_third_none"), bottom: 6)
        }
        for s in listed ?? [] {
            label(t("sources_third_row", ["name": s.name, "maintainer": s.maintainer, "description": s.description]), top: 6, bottom: 4)
            var views: [NSView] = [button(t("btn_view_code")) {
                if let u = URL(string: s.repo) { NSWorkspace.shared.open(u) }
            }]
            if flow.isSourceOn(s.url) {
                let on = NSTextField(labelWithString: t("sources_third_on"))
                on.font = MainWindowController.bodyBoldFont
                views.append(on)
            } else {
                let b = button(t("btn_turn_on")) { [weak self] in self?.flow.previewListedSource(s) }
                b.isEnabled = !flow.sourceChecking
                views.append(b)
            }
            bodyStack.addArrangedSubview(row(views))
            addSpacer(8, bodyStack)
        }
        if flow.sourceFromList { renderSourceCheck() }
    }

    /// The source just checked, waiting for the trust tick, and what the last step said.
    private func renderSourceCheck() {
        if let p = flow.pendingSource {
            label(p.name, MainWindowController.bodyBoldFont, top: 8, bottom: 4)
            label(t("sources_key_label", ["key_id": p.keyId]), bottom: 6)
            label(p.trustWarning, MainWindowController.bodyBoldFont, bottom: 8)
            let add = button(t(flow.sourceFromList ? "btn_turn_on" : "btn_add_source"), primary: true) { [weak self] in
                _ = self?.flow.confirmAddSource(trusted: self?.trustBox?.state == .on)
            }
            add.isEnabled = false
            let tick = ClosureButton(checkboxWithTitle: t("sources_trust_tick")) { sender in
                add.isEnabled = sender.state == .on
            }
            tick.font = MainWindowController.bodyFont
            trustBox = tick
            bodyStack.addArrangedSubview(tick)
            addSpacer(10, bodyStack)
            bodyStack.addArrangedSubview(add)
            addSpacer(10, bodyStack)
            addSourceButton = add
        }
        if let m = flow.sourceError ?? flow.sourceStatus {
            label(m, MainWindowController.bodyBoldFont, top: 8, bottom: 4)
        }
    }

    private func browseSourceFolder() {
        guard let w = window else { return }
        let p = NSOpenPanel()
        p.canChooseDirectories = true
        p.canChooseFiles = false
        p.message = t("sources_title")
        p.beginSheetModal(for: w) { [weak self] r in
            if r == .OK, let u = p.url {
                self?.sourceField?.stringValue = u.path
            }
        }
    }

    private func renderPreparing() {
        bottom(back: nil, primary: nil)
        label(t(flow.preparingAction == "restore" ? "prep_title_remove" : "prep_title_install"), MainWindowController.titleFont, top: 12, bottom: 16)
        label(t("prep_wait_note"), bottom: 24)
        let bar = progressBar(flow.progressFraction)
        addFull(bar, top: 8, bottom: 16)
        prepBar = bar
        prepLabel = label(flow.progressText, MainWindowController.bodyBoldFont, bottom: 12)
    }

    // feature: flow.done
    private func renderDone() {
        bottom(back: (t("btn_start_over"), { [weak self] in self?.flow.startOver() }),
               primary: (t("btn_close"), true, { NSApp.terminate(nil) }))
        label(t("done_title"), MainWindowController.titleFont, top: 12, bottom: 20)
        label(flow.doneMessage, MainWindowController.bodyBoldFont, bottom: 16)
        if let r = flow.applyReport {
            if r.armAction == "restore" {
                label(t("done_removed_line"), bottom: 12)
            } else if !r.apps.isEmpty {
                let names = flow.appNames()
                label(t("done_apps_line", ["apps": r.apps.map { names[$0] ?? $0 }.joined(separator: ", ")]), bottom: 12)
            }
        }
        if let w = flow.ejectWarning {
            label(w, MainWindowController.bodyBoldFont, top: 8, bottom: 8)
        }
    }

    private func renderError() {
        let extras: [(String, () -> Void)] = flow.canSaveReport ? [(t("btn_save_report"), { [weak self] in self?.saveReport() })] : []
        bottom(back: nil, extras: extras, primary: (t("btn_try_again"), true, { [weak self] in self?.flow.back() }))
        label(flow.errorTitle.isEmpty ? t("err_title") : flow.errorTitle, MainWindowController.titleFont, top: 12, bottom: 18)
        label(flow.errorMessage, bottom: 16)
        reportStatus = label("", MainWindowController.bodyBoldFont, top: 8, bottom: 8)
    }

    private func saveReport() {
        guard let w = window else { return }
        let def = flow.defaultReportPath()
        let p = NSSavePanel()
        p.title = t("btn_save_report")
        p.directoryURL = URL(fileURLWithPath: FS.dirname(def))
        p.nameFieldStringValue = FS.basename(def)
        p.allowedFileTypes = ["zip"]
        p.beginSheetModal(for: w) { [weak self] r in
            guard r == .OK, let u = p.url, let s = self else { return }
            do {
                try s.flow.saveReport(u.path)
            } catch {
                s.reportStatus?.stringValue = t("report_save_failed")
            }
        }
    }

    // MARK: closing

    // feature: flow.busy_close
    func windowShouldClose(_ sender: NSWindow) -> Bool {
        if flow.isBusy() {
            let a = NSAlert()
            a.messageText = t("app_title")
            a.informativeText = t("prep_busy_close")
            a.alertStyle = .warning
            a.beginSheetModal(for: sender, completionHandler: nil)
            return false
        }
        return true
    }
}

/// NSButton with a closure (push buttons and checkboxes).
final class ClosureButton: NSButton {
    private var handler: ((NSButton) -> Void)?

    convenience init(title: String, action: @escaping () -> Void) {
        self.init(frame: .zero)
        self.title = title
        self.setButtonType(.momentaryPushIn)
        self.handler = { _ in action() }
        self.target = self
        self.action = #selector(fire)
    }

    convenience init(checkboxWithTitle title: String, action: @escaping (NSButton) -> Void) {
        self.init(frame: .zero)
        self.title = title
        self.setButtonType(.switch)
        self.handler = action
        self.target = self
        self.action = #selector(fire)
    }

    @objc private func fire() {
        handler?(self)
    }
}
