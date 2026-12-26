import SwiftUI
import Capacitor
import NativeAudioPlugin
import WebKit

struct CapacitorView: UIViewControllerRepresentable {
    func makeUIViewController(context: Context) -> CAPBridgeViewController {
        let controller = ServerBridgeViewController()
        // Builds the bridge and loads its plugins now, so a link or notification a cold start
        // came with finds them.
        controller.loadViewIfNeeded()
        AppShell.shared.attach(controller)
        return controller
    }

    func updateUIViewController(_ controller: CAPBridgeViewController, context: Context) {}
}

/// The bridge, pointed at the server the user chose on the bundled page (stored by the plugin's
/// `ShellServerPlugin`). Without a choice it keeps the build's own `server.url`, and without that
/// it shows the bundled page, which asks for one.
final class ServerBridgeViewController: CAPBridgeViewController {
    private var themeObservation: NSKeyValueObservation?
    private var firstLoadObservation: NSKeyValueObservation?
    private var pendingStartPath: String?

    override func instanceDescriptor() -> InstanceDescriptor {
        let descriptor = super.instanceDescriptor()
        if let chosen = UserDefaults.standard.string(forKey: ShellServerPlugin.storageKey),
           let url = URL(string: chosen), ShellServerPlugin.isAllowedServerURL(url) {
            descriptor.serverURL = chosen
            if let pendingPath = UserDefaults.standard.string(forKey: ShellServerPlugin.pendingStartPathKey),
               ShellServerPlugin.isSafeStartPath(pendingPath) {
                UserDefaults.standard.removeObject(forKey: ShellServerPlugin.pendingStartPathKey)
                pendingStartPath = pendingPath
            }
            // The signed-in home, as for a build's own server (capacitor.config.ts). Capacitor exits
            // the app when the bundle has no file at this path (www/overview), so a pairing path
            // cannot start here: it is loaded after this page (openPendingStartPath).
            descriptor.appStartPath = "/overview"
        }
        return descriptor
    }

    override func capacitorDidLoad() {
        super.capacitorDidLoad()
        followThemeColor()
        openPendingStartPath()
    }

    /// Loads the pairing or Quick Connect page once the first page is in. Not sooner: Capacitor
    /// answers an interrupted load with the "cannot be reached" page.
    private func openPendingStartPath() {
        guard let path = pendingStartPath, let webView,
              let server = bridge?.config.serverURL,
              let target = URL(string: path, relativeTo: server)?.absoluteURL,
              target.host == server.host else { return }
        pendingStartPath = nil
        firstLoadObservation = webView.observe(\.isLoading) { [weak self] webView, _ in
            guard !webView.isLoading, webView.url?.host == server.host else { return }
            self?.firstLoadObservation = nil
            DispatchQueue.main.async { webView.load(URLRequest(url: target)) }
        }
    }

    /// The status bar's text follows the page under it: white over a dark page, black over a light
    /// one. The pages keep `<meta name="theme-color">` on the surface they paint (the root layout
    /// does, for Safari's tab bar and the installed web app), which is not always the system's
    /// appearance: the app has its own theme setting, and Now Playing is dark in either.
    private func followThemeColor() {
        guard let webView else { return }
        themeObservation = webView.observe(\.themeColor, options: [.initial]) { [weak self] webView, _ in
            DispatchQueue.main.async {
                self?.applyStatusBarStyle(for: webView.themeColor)
            }
        }
    }

    private func applyStatusBarStyle(for color: UIColor?) {
        guard let bridge else { return }
        var white: CGFloat = 1
        guard let color, color.getWhite(&white, alpha: nil) else {
            bridge.statusBarStyle = .default
            return
        }
        bridge.statusBarStyle = white < 0.5 ? .lightContent : .darkContent
    }
}
