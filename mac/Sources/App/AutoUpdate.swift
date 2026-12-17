// Release builds only (ENABLE_AUTO_UPDATE, set by build.sh --release and the release workflow): wires the
// Updater to GitHub Releases, a first check 30 s after launch, then every 4 hours and on wake. Developer
// builds compile the stubs, so a copy run from a work tree never replaces itself.
import AppKit

enum AutoUpdate {
    static var onStatusChanged: (() -> Void)?
    /// The screenshot tour shows the pending-update footer with this.
    static var showcaseStatus: String?

#if ENABLE_AUTO_UPDATE
    static let latestURL = "https://github.com/VladislavEkimtcov/g80-installer/releases/latest"
    static let assetURLFormat = "https://github.com/VladislavEkimtcov/g80-installer/releases/download/%@/G80-Apps-macOS.zip"
    private static var updater: Updater?
    private static var timer: Timer?
    private static let queue = DispatchQueue(label: "g80.autoupdate", qos: .utility)

    static var isEnabled: Bool { return true }

    static var statusText: String? {
        return showcaseStatus ?? updater?.displayStatus
    }

    static func start() {
        let info = Bundle.main.infoDictionary ?? [:]
        let u = Updater(UpdaterConfig(latestURL: latestURL, assetURLFormat: assetURLFormat,
                                      appPath: Bundle.main.bundlePath,
                                      bundleId: (info["CFBundleIdentifier"] as? String) ?? "",
                                      currentVersion: (info["CFBundleShortVersionString"] as? String) ?? "0.0.0"))
        u.onStatusChanged = {
            DispatchQueue.main.async { onStatusChanged?() }
        }
        updater = u
        queue.async { u.start() }
        timer = Timer.scheduledTimer(withTimeInterval: 30, repeats: false) { _ in
            checkAsync()
            timer = Timer.scheduledTimer(withTimeInterval: 4 * 3600, repeats: true) { _ in checkAsync() }
        }
        NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { _ in
            checkAsync()
        }
    }

    static func checkAsync() {
        guard let u = updater, !u.isUpdatePending else { return }
        queue.async { u.checkNow() }
    }

    static func applyPending() {
        updater?.applyPending()
    }
#else
    static var isEnabled: Bool { return false }
    static var statusText: String? { return showcaseStatus }
    static func start() {}
    static func checkAsync() {}
    static func applyPending() {}
#endif
}
