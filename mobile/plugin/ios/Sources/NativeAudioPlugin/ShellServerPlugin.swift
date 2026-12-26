import AVFoundation
import Capacitor
import Foundation
import UIKit

/// Which MusicHoarder server the app loads. The app ships without one (a build may still name a
/// default, `MH_SERVER_URL`), so the bundled page asks for an address and hands it here. The app
/// itself reads and validates the choice when it builds its web view (`CapacitorView.swift`)
/// using `ShellServerPlugin.storageKey` and `ShellServerPlugin.isAllowedServerURL(_:)`.
///
/// The web side is `mobile/www/index.html` and `frontend/src/lib/native/shell.ts`.
@objc(ShellServerPlugin)
public class ShellServerPlugin: CAPPlugin, CAPBridgedPlugin {
    public let identifier = "ShellServerPlugin"
    public let jsName = "ShellServer"
    public let pluginMethods: [CAPPluginMethod] = [
        CAPPluginMethod(name: "getServer", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "setServer", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "clearServer", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "checkServer", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "takePendingPairing", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "scanQrCode", returnType: CAPPluginReturnPromise)
    ]

    /// Active QR scanner sheet or pending permission request, touched only on the main queue.
    private weak var activeQrScanner: QrScannerViewController?
    private var isRequestingQrCamera = false

    /// UserDefaults keys shared with the iOS app (`CapacitorView.swift` and `App.swift`).
    public static let storageKey = "MusicHoarderServerURL"
    public static let pendingStartPathKey = "MusicHoarderPendingStartPath"
    public static let pendingPairUrlKey = "MusicHoarderPendingPairURL"
    public static let pendingPairTokenKey = "MusicHoarderPendingPairToken"
    /// Posted (after the call resolves) to make the app build its web view again for the choice.
    static let changedNotification = Notification.Name("MusicHoarderServerChanged")

    /// The server the app has loaded, or null when it is showing the bundled page with none.
    @objc func getServer(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            let loaded = self.bridge?.config.serverURL
            let remote = loaded.flatMap { Self.origin(of: $0) }
            call.resolve([
                "url": remote?.absoluteString ?? NSNull()
            ])
        }
    }

    /// Take `url` as the server, if it is a MusicHoarder server reachable over https (or plain http
    /// on a private LAN host), and load it. Rejected with a code the page words: `invalid`,
    /// `public_http`, `unreachable` or `not_musichoarder`.
    @objc func setServer(_ call: CAPPluginCall) {
        guard let raw = call.getString("url") else {
            call.reject("That is not a web address.", "invalid")
            return
        }
        let origin: URL
        switch Self.parse(raw) {
        case .valid(let parsed):
            origin = parsed
        case .publicHTTP:
            call.reject("Public server addresses must use https.", "public_http")
            return
        case .invalid:
            call.reject("That is not a web address.", "invalid")
            return
        }
        let startPath = call.getString("startPath")
        Self.verify(origin) { result in
            DispatchQueue.main.async {
                switch result {
                case .success:
                    UserDefaults.standard.set(origin.absoluteString, forKey: Self.storageKey)
                    if Self.isSafeStartPath(startPath) {
                        UserDefaults.standard.set(startPath, forKey: Self.pendingStartPathKey)
                    } else {
                        UserDefaults.standard.removeObject(forKey: Self.pendingStartPathKey)
                    }
                    call.resolve(["url": origin.absoluteString])
                    Self.announceChange()
                case .failure(let error):
                    call.reject(error.message, error.code)
                }
            }
        }
    }

    /// Forget the choice: the app loads the build's own server again, or asks for one.
    @objc func clearServer(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            UserDefaults.standard.removeObject(forKey: Self.storageKey)
            UserDefaults.standard.removeObject(forKey: Self.pendingStartPathKey)
            UserDefaults.standard.removeObject(forKey: Self.pendingPairUrlKey)
            UserDefaults.standard.removeObject(forKey: Self.pendingPairTokenKey)
            call.resolve()
            Self.announceChange()
        }
    }

    /// Take any pending QR pairing handoff stashed by `AppShell` (for private-LAN HTTP confirmation).
    @objc func takePendingPairing(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            let url = UserDefaults.standard.string(forKey: Self.pendingPairUrlKey)
            let token = UserDefaults.standard.string(forKey: Self.pendingPairTokenKey)
            UserDefaults.standard.removeObject(forKey: Self.pendingPairUrlKey)
            UserDefaults.standard.removeObject(forKey: Self.pendingPairTokenKey)
            call.resolve([
                "url": url ?? NSNull(),
                "token": token ?? NSNull()
            ])
        }
    }

    /// Check whether the active server is reachable and still answers as MusicHoarder, without
    /// mutating stored preferences or reloading the web view. Resolves `{ status }` with `ok`,
    /// `unreachable`, or `not_musichoarder`.
    @objc func checkServer(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            let loaded = self.bridge?.config.serverURL
            guard let origin = loaded.flatMap({ Self.origin(of: $0) }) else {
                call.resolve(["status": "unreachable"])
                return
            }
            Self.verify(origin) { result in
                DispatchQueue.main.async {
                    switch result {
                    case .success:
                        call.resolve(["status": "ok"])
                    case .failure(let error):
                        call.resolve(["status": error.code])
                    }
                }
            }
        }
    }

    /// Present a native iOS QR scanner sheet and resolve with `{ value }` when a QR code is read,
    /// or `{ cancelled: true, action: "close" | "paste" }` when dismissed. Rejects with
    /// `permission_denied`, `unavailable`, or `in_progress`.
    @objc func scanQrCode(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            if self.activeQrScanner != nil || self.isRequestingQrCamera {
                call.reject("A QR scanner is already open.", "in_progress")
                return
            }
            let hasCamera = AVCaptureDevice.default(for: .video) != nil
            let status = AVCaptureDevice.authorizationStatus(for: .video)
            switch Self.qrCameraReadiness(hasCamera: hasCamera, authorizationStatus: status) {
            case .unavailable:
                call.reject("No camera is available on this device.", "unavailable")
            case .permissionDenied:
                call.reject("Camera access was not granted.", "permission_denied")
            case .ready:
                self.presentQrScanner(call)
            case .requestPermission:
                self.isRequestingQrCamera = true
                AVCaptureDevice.requestAccess(for: .video) { granted in
                    DispatchQueue.main.async {
                        self.isRequestingQrCamera = false
                        if granted {
                            self.presentQrScanner(call)
                        } else {
                            call.reject("Camera access was not granted.", "permission_denied")
                        }
                    }
                }
            }
        }
    }

    private func presentQrScanner(_ call: CAPPluginCall) {
        guard let presenter = Self.topViewController(from: bridge?.viewController) else {
            call.reject("Camera preview could not be opened.", "unavailable")
            return
        }
        let scanner = QrScannerViewController { [weak self] outcome in
            self?.activeQrScanner = nil
            call.resolve(Self.qrScanResponse(for: outcome))
        }
        activeQrScanner = scanner
        presenter.present(scanner, animated: true)
    }

    private static func topViewController(from root: UIViewController?) -> UIViewController? {
        var current = root
        while let presented = current?.presentedViewController {
            current = presented
        }
        return current
    }

    // MARK: - Helpers

    enum QrCameraReadiness: Equatable {
        case ready
        case requestPermission
        case permissionDenied
        case unavailable
    }

    static func qrCameraReadiness(
        hasCamera: Bool,
        authorizationStatus: AVAuthorizationStatus
    ) -> QrCameraReadiness {
        guard hasCamera else { return .unavailable }
        switch authorizationStatus {
        case .authorized:
            return .ready
        case .notDetermined:
            return .requestPermission
        case .denied, .restricted:
            return .permissionDenied
        @unknown default:
            return .permissionDenied
        }
    }

    static func qrScanResponse(for outcome: QrScanOutcome) -> [String: Any] {
        switch outcome {
        case .scanned(let value):
            return ["value": value]
        case .cancelled:
            return ["cancelled": true, "action": "close"]
        case .pasteLink:
            return ["cancelled": true, "action": "paste"]
        }
    }

    /// After the reply has had a moment to reach the page that asked.
    private static func announceChange() {
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.1) {
            NotificationCenter.default.post(name: changedNotification, object: nil)
        }
    }

    public static func isSafeStartPath(_ path: String?) -> Bool {
        guard let path, !path.isEmpty else { return false }
        guard path.hasPrefix("/"), !path.hasPrefix("//") else { return false }
        return !path.contains("\r") && !path.contains("\n") && !path.contains("\\")
    }

    enum ParseResult: Equatable {
        case valid(URL)
        case publicHTTP
        case invalid
    }

    /// "music.example.com", "https://music.example.com/overview" → "https://music.example.com".
    /// Scheme-less inputs default to https. Plain http is allowed only for private LAN hosts
    /// (RFC 1918, RFC 4193, link-local, Tailscale CGNAT, loopback, and `.local` hostnames);
    /// public http hosts return `.publicHTTP`.
    static func parse(_ raw: String) -> ParseResult {
        let text = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if text.isEmpty { return .invalid }
        let candidate = text.contains("://") ? text : "https://" + text
        guard let components = URLComponents(string: candidate),
              let url = components.url,
              let normalized = origin(of: url)
        else { return .invalid }
        return isAllowedServerURL(normalized) ? .valid(normalized) : .publicHTTP
    }

    static func origin(of url: URL) -> URL? {
        guard let scheme = url.scheme?.lowercased(), scheme == "https" || scheme == "http",
              let host = url.host?.lowercased(), !host.isEmpty,
              !host.hasPrefix("."), !host.contains("..") else { return nil }
        if let port = url.port, port <= 0 || port > 65535 { return nil }
        var parts = URLComponents()
        parts.scheme = scheme
        // `URL.host` gives an IPv6 address without the brackets that `URLComponents` needs.
        parts.host = host.contains(":") ? "[\(host)]" : host
        parts.port = url.port
        return parts.url
    }

    /// Matches `parse(_:)`: https for any host, or plain http for private LAN hosts (RFC 1918,
    /// RFC 4193, link-local, Tailscale CGNAT, loopback, and `.local` names).
    public static func isAllowedServerURL(_ url: URL) -> Bool {
        guard let scheme = url.scheme?.lowercased(),
              let host = url.host?.lowercased(), !host.isEmpty else { return false }
        if scheme == "https" { return true }
        guard scheme == "http" else { return false }
        return isPrivateLanHost(host)
    }

    static func isPrivateLanHost(_ host: String) -> Bool {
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
            // Loopback ::1
            if bytes[0..<15].allSatisfy({ $0 == 0 }) && bytes[15] == 1 { return true }
            // Unique Local fc00::/7 (RFC 4193)
            if (bytes[0] & 0xfe) == 0xfc { return true }
            // Link-local fe80::/10
            if bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0x80 { return true }
            // IPv4-mapped IPv6 ::ffff:a.b.c.d
            if bytes[0..<10].allSatisfy({ $0 == 0 }) && bytes[10] == 0xff && bytes[11] == 0xff {
                return isPrivateIPv4Bytes(bytes[12], bytes[13])
            }
        }
        return false
    }

    private static func isPrivateIPv4Bytes(_ b0: UInt8, _ b1: UInt8) -> Bool {
        if b0 == 10 { return true }                       // 10.0.0.0/8 (RFC 1918)
        if b0 == 127 { return true }                      // 127.0.0.0/8 (loopback)
        if b0 == 169 && b1 == 254 { return true }         // 169.254.0.0/16 (link-local)
        if b0 == 172 && (b1 & 0xf0) == 16 { return true } // 172.16.0.0/12 (RFC 1918)
        if b0 == 192 && b1 == 168 { return true }         // 192.168.0.0/16 (RFC 1918)
        if b0 == 100 && (b1 & 0xc0) == 64 { return true } // 100.64.0.0/10 (Tailscale CGNAT)
        return false
    }

    private struct Failure: Error {
        let code: String
        let message: String
    }

    /// The server's web app manifest names MusicHoarder: anything else (a typo that happens to
    /// load, a captive portal) would leave the app on a page with no way back to this one.
    private static func verify(_ origin: URL, completion: @escaping (Result<Void, Failure>) -> Void) {
        var request = URLRequest(url: origin.appendingPathComponent("manifest.webmanifest"))
        request.timeoutInterval = 15
        request.cachePolicy = .reloadIgnoringLocalCacheData
        URLSession.shared.dataTask(with: request) { data, response, error in
            if error != nil {
                completion(.failure(Failure(code: "unreachable", message: "Could not reach that address.")))
                return
            }
            let status = (response as? HTTPURLResponse)?.statusCode ?? 0
            let finalOrigin = response?.url.flatMap { Self.origin(of: $0) }
            guard (200..<300).contains(status), finalOrigin == origin, let data,
                  let manifest = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  (manifest["name"] as? String) == "MusicHoarder"
            else {
                completion(.failure(Failure(
                    code: "not_musichoarder", message: "That address is not a MusicHoarder server.")))
                return
            }
            completion(.success(()))
        }.resume()
    }
}
