import SwiftUI
import Capacitor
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
/// `ShellServerPlugin`, under the same key). Without a choice it keeps the build's own
/// `server.url`, and without that it shows the bundled page, which asks for one.
final class ServerBridgeViewController: CAPBridgeViewController {
    static let storageKey = "MusicHoarderServerURL"
    static let pendingStartPathKey = "MusicHoarderPendingStartPath"
    static let pendingPairUrlKey = "MusicHoarderPendingPairURL"
    static let pendingPairTokenKey = "MusicHoarderPendingPairToken"

    private var themeObservation: NSKeyValueObservation?

    override func instanceDescriptor() -> InstanceDescriptor {
        let descriptor = super.instanceDescriptor()
        if let chosen = UserDefaults.standard.string(forKey: Self.storageKey),
           let url = URL(string: chosen), Self.isAllowedServerURL(url) {
            descriptor.serverURL = chosen
            if let pendingPath = UserDefaults.standard.string(forKey: Self.pendingStartPathKey),
               Self.isSafeStartPath(pendingPath) {
                UserDefaults.standard.removeObject(forKey: Self.pendingStartPathKey)
                descriptor.appStartPath = pendingPath
            } else {
                // The signed-in home, as for a build's own server (capacitor.config.ts). iOS also
                // wants the file at this path in the bundle (www/overview).
                descriptor.appStartPath = "/overview"
            }
        }
        return descriptor
    }

    static func isSafeStartPath(_ path: String?) -> Bool {
        guard let path, !path.isEmpty else { return false }
        guard path.hasPrefix("/"), !path.hasPrefix("//") else { return false }
        return !path.contains("\r") && !path.contains("\n") && !path.contains("\\")
    }

    /// Matches `ShellServerPlugin.parse(_:)`: https for any host, or plain http for private LAN
    /// hosts (RFC 1918, RFC 4193, link-local, Tailscale CGNAT, loopback, and `.local` names).
    static func isAllowedServerURL(_ url: URL) -> Bool {
        guard let scheme = url.scheme?.lowercased(),
              let host = url.host?.lowercased(), !host.isEmpty else { return false }
        if scheme == "https" { return true }
        guard scheme == "http" else { return false }
        return isPrivateLanHost(host)
    }

    private static func isPrivateLanHost(_ host: String) -> Bool {
        var clean = host.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if clean.hasPrefix("[") && clean.hasSuffix("]") {
            clean = String(clean.dropFirst().dropLast())
        }
        if let zone = clean.firstIndex(of: "%") {
            clean = String(clean[..<zone])
        }
        while clean.hasSuffix(".") {
            clean.removeLast()
        }
        if clean.isEmpty || clean.hasPrefix(".") || clean.contains("..") {
            return false
        }
        if clean == "localhost" || clean.hasSuffix(".localhost") { return true }
        if clean.hasSuffix(".local") { return clean.count > ".local".count }

        var v4 = in_addr()
        if inet_pton(AF_INET, clean, &v4) == 1 {
            let ip = UInt32(bigEndian: v4.s_addr)
            return isPrivateIPv4Bytes(UInt8((ip >> 24) & 0xff), UInt8((ip >> 16) & 0xff))
        }

        var v6 = in6_addr()
        if inet_pton(AF_INET6, clean, &v6) == 1 {
            let bytes = withUnsafeBytes(of: v6) { Array($0) }
            guard bytes.count == 16 else { return false }
            if bytes[0..<15].allSatisfy({ $0 == 0 }) && bytes[15] == 1 { return true }
            if (bytes[0] & 0xfe) == 0xfc { return true }
            if bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0x80 { return true }
            if bytes[0..<10].allSatisfy({ $0 == 0 }) && bytes[10] == 0xff && bytes[11] == 0xff {
                return isPrivateIPv4Bytes(bytes[12], bytes[13])
            }
        }
        return false
    }

    private static func isPrivateIPv4Bytes(_ b0: UInt8, _ b1: UInt8) -> Bool {
        if b0 == 10 || b0 == 127 { return true }
        if b0 == 169 && b1 == 254 { return true }
        if b0 == 172 && (b1 & 0xf0) == 16 { return true }
        if b0 == 192 && b1 == 168 { return true }
        if b0 == 100 && (b1 & 0xc0) == 64 { return true }
        return false
    }

    override func capacitorDidLoad() {
        super.capacitorDidLoad()
        followThemeColor()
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
