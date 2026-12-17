// G80 Apps for macOS: native AppKit, no runtime to install. Arguments (developers and tests only):
//   --fake-drives <dir>     every subfolder is a drive; eject only logs (as the reference's --fake-drives)
//   --source <url|folder>   use only this source
//   --config-dir <dir>      instead of ~/Library/Application Support/G80 Apps
//   --screenshot-tour <dir> walk every screen and save PNGs there, then quit (with --fake-drives)
import AppKit

// feature: dev.fake_drives
struct LaunchOptions {
    var fakeDrives: String?
    var source: String?
    var configDir: String?
    var tourOut: String?
    var tourExtraSource: String?
    var today: String?

    static func parse(_ args: [String]) -> LaunchOptions {
        var o = LaunchOptions()
        var i = 1
        func next() -> String? {
            i += 1
            return i < args.count ? args[i] : nil
        }
        while i < args.count {
            switch args[i] {
            case "--fake-drives": o.fakeDrives = next()
            case "--source": o.source = next()
            case "--config-dir": o.configDir = next()
            case "--screenshot-tour": o.tourOut = next()
            case "--tour-extra-source": o.tourExtraSource = next()
            case "--today": o.today = next()
            default: break  // -psn_… from Finder, -NSDocumentRevisionsDebugMode from Xcode, etc.
            }
            i += 1
        }
        return o
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    let options = LaunchOptions.parse(CommandLine.arguments)
    var controller: MainWindowController?
    private var statusItem: NSMenuItem?
    private var tour: ScreenshotTour?

    func applicationDidFinishLaunching(_ notification: Notification) {
        buildMenu()
        var listFn: (() throws -> [Drive])?
        var ejectFn: ((String) throws -> Void)?
        let cfg = options.configDir
        if let fake = options.fakeDrives {
            listFn = { Drives.listFake(fake) }
            ejectFn = { mount in InstallerLog.write("fake_eject mount=\(mount)", configDir: cfg ?? Config.defaultDir) }
        }
        let today = options.today
        let flow = Flow(configDir: cfg, listDrives: listFn, eject: ejectFn, overrideSource: options.source,
                        today: today.map { d in { d } })
        let c = MainWindowController(flow: flow)
        controller = c
        c.showWindow(nil)
        NSApp.activate(ignoringOtherApps: true)

        AutoUpdate.onStatusChanged = { [weak self] in self?.refreshUpdateStatus() }
        if options.tourOut == nil {
            AutoUpdate.start()
        }
        refreshUpdateStatus()

        if let out = options.tourOut {
            let t = ScreenshotTour(controller: c, outDir: out, extraSource: options.tourExtraSource) {
                NSApp.terminate(nil)
            }
            tour = t
            t.run()
        }
    }

    func refreshUpdateStatus() {
        let s = AutoUpdate.statusText
        statusItem?.title = s ?? ""
        statusItem?.isHidden = s == nil
        let pending = s?.hasPrefix("Updating on restart") ?? false
        controller?.setFooter(pending ? s : nil)
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        return true
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        if let c = controller, c.flow.isBusy(), let w = c.window {
            _ = c.windowShouldClose(w)
            return .terminateCancel
        }
        return .terminateNow
    }

    func applicationWillTerminate(_ notification: Notification) {
        AutoUpdate.applyPending()
    }

    private func buildMenu() {
        let main = NSMenu()
        let appItem = NSMenuItem()
        main.addItem(appItem)
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "About G80 Apps", action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)), keyEquivalent: "")
        appMenu.addItem(.separator())
        let status = NSMenuItem(title: "", action: nil, keyEquivalent: "")
        status.isEnabled = false
        status.isHidden = true
        appMenu.addItem(status)
        statusItem = status
        if AutoUpdate.isEnabled {
            appMenu.addItem(withTitle: "Check for Updates", action: #selector(checkForUpdates), keyEquivalent: "").target = self
        }
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "Hide G80 Apps", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        appMenu.addItem(withTitle: "Quit G80 Apps", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        appItem.submenu = appMenu

        // Edit: copy and paste into the source address and backup folder fields
        let editItem = NSMenuItem()
        main.addItem(editItem)
        let edit = NSMenu(title: "Edit")
        edit.addItem(withTitle: "Cut", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        edit.addItem(withTitle: "Copy", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        edit.addItem(withTitle: "Paste", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        edit.addItem(withTitle: "Select All", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        editItem.submenu = edit

        let winItem = NSMenuItem()
        main.addItem(winItem)
        let win = NSMenu(title: "Window")
        win.addItem(withTitle: "Minimize", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        win.addItem(withTitle: "Close", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        winItem.submenu = win
        NSApp.windowsMenu = win
        NSApp.mainMenu = main
    }

    @objc private func checkForUpdates() {
        AutoUpdate.checkAsync()
    }
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.regular)
app.run()
