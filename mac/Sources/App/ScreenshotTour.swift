// --screenshot-tour: walk every screen with fake drives and save the window as PNGs (docs/screens/mac/).
// The same eight screens as the reference's tools/screenshots.py, plus the pending-update footer.
import AppKit

// feature: dev.screenshots
final class ScreenshotTour {
    let controller: MainWindowController
    let outDir: String
    let extraSource: String?
    let finish: () -> Void
    private var steps: [(String?, () -> Void)] = []
    private var shots: [String] = []

    init(controller: MainWindowController, outDir: String, extraSource: String?, finish: @escaping () -> Void) {
        self.controller = controller
        self.outDir = outDir
        self.extraSource = extraSource
        self.finish = finish
    }

    private var flow: Flow { return controller.flow }

    func run() {
        try? FS.mkdirs(outDir)
        controller.window?.setFrame(NSRect(x: 80, y: 120, width: 940, height: 680), display: true)
        steps = [
            ("01_welcome.png", {}),
            ("02_insert.png", { self.flow.nextFromWelcome(autoPoll: false, background: false); self.flow.pollDrives(background: false) }),
            ("03_card.png", { self.flow.selectDrive(self.flow.drives[0], background: false) }),
            ("04_backup.png", {
                self.controller.showcaseBackupFolder("/Users/you/Documents/G80 card backup 2026-12-14")
                self.flow.openBackup()
            }),
            (nil, { self.flow.back() }),
            ("05_sources.png", {
                self.flow.openSources()
                if let e = self.extraSource {
                    self.flow.previewSource(e, background: false)
                }
            }),
            (nil, { self.flow.back() }),
            ("06_preparing.png", { self.flow.showcasePreparing(0.65, t("prep_step_write")) }),
            (nil, { self.flow.showcaseBackToCard() }),
            ("07_done.png", { self.flow.startInstall(background: false) }),
            ("08_error.png", { self.flow.back(); self.flow.selectDrive(self.flow.drives.first { $0.label == "MAGIC_SD" } ?? self.flow.drives[0], background: false) }),
            ("10_card_updates.png", {
                self.flow.back()
                if let d = self.flow.drives.first(where: { $0.label == "OLD_SD" }) {
                    self.flow.selectDrive(d, background: false)
                }
            }),
            ("09_update_pending.png", {
                self.flow.startOver()
                AutoUpdate.showcaseStatus = "Updating on restart (v\(Bundle.main.infoDictionary?["CFBundleShortVersionString"] ?? "0.4.0") -> v9.9.9)"
                AutoUpdate.onStatusChanged?()
            }),
        ]
        next(0)
    }

    private func next(_ i: Int) {
        if i >= steps.count {
            print("captured \(shots.count) screenshot(s) in \(outDir)")
            for s in shots { print("  \(s)") }
            finish()
            return
        }
        let (name, act) = steps[i]
        act()
        // let queued main-thread renders and layout settle before the capture
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.6) {
            self.controller.render()
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.4) {
                if let n = name {
                    self.snap(n)
                }
                self.next(i + 1)
            }
        }
    }

    private func snap(_ name: String) {
        guard let w = controller.window else { return }
        let path = FS.join(outDir, name)
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
        p.arguments = ["-x", "-o", "-l", "\(w.windowNumber)", path]
        try? p.run()
        p.waitUntilExit()
        if p.terminationStatus == 0 && FS.size(path) > 0 {
            shots.append(path)
            return
        }
        // no Screen Recording permission: draw the window's own content instead (no title bar)
        guard let view = w.contentView?.superview ?? w.contentView,
              let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { return }
        view.cacheDisplay(in: view.bounds, to: rep)
        if let png = rep.representation(using: .png, properties: [:]) {
            try? png.write(to: URL(fileURLWithPath: path))
            shots.append(path + " (drawn, no title bar)")
        }
    }
}
