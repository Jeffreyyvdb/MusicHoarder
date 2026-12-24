import SwiftUI
import Capacitor
import UserNotifications
import WidgetBridge

@main
struct MusicHoarderApp: App {
    @UIApplicationDelegateAdaptor(AppDelegate.self) var appDelegate
    @ObservedObject private var shell = AppShell.shared

    var body: some Scene {
        WindowGroup {
            CapacitorView()
                // A new id is a new web view: the bundled page chose (or forgot) a server.
                .id(shell.generation)
                .ignoresSafeArea()
                .onOpenURL { url in
                    shell.open(url)
                    SceneDelegateProxy.shared.handle(openURL: url)
                }
                .onContinueUserActivity(NSUserActivityTypeBrowsingWeb) { activity in
                    SceneDelegateProxy.shared.handle(userActivity: activity)
                }
        }
    }
}

/// What the app does around its one web view: builds it again for a new server, takes the
/// `musichoarder://` links it is opened with, and hands the `Push` plugin the notification a cold
/// start came from once the plugin is there to take it.
final class AppShell: ObservableObject {
    static let shared = AppShell()

    @Published private(set) var generation = 0
    private weak var bridgeController: CAPBridgeViewController?
    private var launchNotification: UNNotificationResponse?

    private init() {
        NotificationCenter.default.addObserver(
            forName: Notification.Name("MusicHoarderServerChanged"), object: nil, queue: .main
        ) { [weak self] _ in
            self?.generation += 1
        }
    }

    /// Called by `CapacitorView` with each bridge it builds, its plugins already loaded.
    func attach(_ controller: CAPBridgeViewController) {
        bridgeController = controller
        deliverLaunchNotification()
    }

    /// A tap on a notification that started the app. iOS promises it to the notification
    /// centre's delegate only when that was set before launch finished, and the bridge may come
    /// later, so the tap is also handed to the `Push` plugin (it listens under this name). The
    /// page takes it from the plugin, as it does a widget's tap.
    func launched(from response: UNNotificationResponse) {
        launchNotification = response
        deliverLaunchNotification()
    }

    private func deliverLaunchNotification() {
        guard bridgeController != nil, let response = launchNotification else { return }
        launchNotification = nil
        NotificationCenter.default.post(name: Notification.Name("MusicHoarderNotificationOpened"), object: response)
    }

    /// Every `musichoarder://` link the app is opened with, on a cold start and a warm one.
    func open(_ url: URL) {
        if let link = WidgetLink(url) {
            openWidgetLink(link)
        } else if url.scheme?.lowercased() == "musichoarder", url.host?.lowercased() == "pair" {
            openPairingLink(url)
        } else {
            openSignInLink(url)
        }
    }

    /// `musichoarder://pair?url=…&token=…`, opened by scanning the pairing QR code from web
    /// settings. Validates the server URL against `ServerBridgeViewController.isAllowedServerURL`
    /// (rejecting public plain-HTTP and invalid URLs). When a server is already configured, rejects
    /// links targeting a different origin. On a fresh install, HTTPS links configure the server and
    /// load `/auth/pair`, while private-LAN HTTP links stash the pending pairing so
    /// `mobile/www/index.html` shows the local-network HTTP confirmation notice first.
    private func openPairingLink(_ url: URL) {
        guard let items = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems,
              let token = items.first(where: { $0.name == "token" })?.value?.trimmingCharacters(in: .whitespacesAndNewlines),
              !token.isEmpty,
              let named = items.first(where: { $0.name == "url" })?.value?.trimmingCharacters(in: .whitespacesAndNewlines),
              let rawOrigin = URL(string: named),
              ServerBridgeViewController.isAllowedServerURL(rawOrigin),
              let origin = Self.normalizedOrigin(of: rawOrigin)
        else { return }

        if let server = bridgeController?.bridge?.config.serverURL,
           let scheme = server.scheme?.lowercased(), scheme == "https" || scheme == "http" {
            guard Self.sameOrigin(origin, server),
                  var targetComponents = URLComponents(url: server, resolvingAgainstBaseURL: false)
            else { return }
            targetComponents.path = "/auth/pair"
            targetComponents.queryItems = [
                URLQueryItem(name: "token", value: token),
                URLQueryItem(name: "source", value: "native")
            ]
            targetComponents.fragment = nil
            guard let target = targetComponents.url else { return }
            bridgeController?.webView?.load(URLRequest(url: target))
            return
        }

        if origin.scheme?.lowercased() == "http" {
            UserDefaults.standard.set(origin.absoluteString, forKey: ServerBridgeViewController.pendingPairUrlKey)
            UserDefaults.standard.set(token, forKey: ServerBridgeViewController.pendingPairTokenKey)
            generation += 1
            return
        }

        var pathComponents = URLComponents()
        pathComponents.path = "/auth/pair"
        pathComponents.queryItems = [
            URLQueryItem(name: "token", value: token),
            URLQueryItem(name: "source", value: "native")
        ]
        guard let startPath = pathComponents.string else { return }
        UserDefaults.standard.set(origin.absoluteString, forKey: ServerBridgeViewController.storageKey)
        UserDefaults.standard.set(startPath, forKey: ServerBridgeViewController.pendingStartPathKey)
        generation += 1
    }

    private static func normalizedOrigin(of url: URL) -> URL? {
        guard let scheme = url.scheme?.lowercased(), scheme == "https" || scheme == "http",
              let host = url.host?.lowercased(), !host.isEmpty else { return nil }
        var parts = URLComponents()
        parts.scheme = scheme
        parts.host = host.contains(":") ? "[\(host)]" : host
        parts.port = url.port
        return parts.url
    }

    /// A tap on a Home Screen widget. What it asked for is left for the page to take
    /// (`Widgets.takeLaunchAction`), so nothing is loaded here: the page moves itself, which
    /// spares a running app a reload, and no address is ever built from a link.
    private func openWidgetLink(_ link: WidgetLink) {
        let shelf = WidgetStore.forThisBundle()?.readShelf() ?? .empty
        guard let action = link.action(in: shelf) else { return }
        LaunchMailbox.shared.put(action)
    }

    /// `musichoarder://auth?token=…&url=…`, the link on the page an emailed sign-in link opens in
    /// Safari when it was asked for from this app (the frontend's `/auth/callback`). The web view
    /// has its own cookies, so the token is spent there: `/auth/app`, loaded in the web view,
    /// passes it to the callback, which sets the session cookie where the app can use it. That
    /// page does so only when a link was asked for from this app, since anything on the phone can
    /// open a `musichoarder://` link with a token of its own.
    private func openSignInLink(_ url: URL) {
        guard url.scheme?.lowercased() == "musichoarder", url.host?.lowercased() == "auth",
              let items = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems,
              let token = items.first(where: { $0.name == "token" })?.value, !token.isEmpty,
              let server = bridgeController?.bridge?.config.serverURL,
              let scheme = server.scheme?.lowercased(), scheme == "https" || scheme == "http",
              var callback = URLComponents(url: server, resolvingAgainstBaseURL: false)
        else { return }

        // The link names the server it was made for. The app only ever loads its own, so a link
        // made for another one, or naming none, goes nowhere.
        guard let named = items.first(where: { $0.name == "url" })?.value,
              let other = URL(string: named), Self.sameOrigin(other, server)
        else { return }

        callback.path = "/auth/app"
        callback.queryItems = [URLQueryItem(name: "token", value: token)]
        callback.fragment = nil
        guard let target = callback.url else { return }
        bridgeController?.webView?.load(URLRequest(url: target))
    }

    private static func sameOrigin(_ left: URL, _ right: URL) -> Bool {
        left.scheme?.lowercased() == right.scheme?.lowercased()
            && left.host?.lowercased() == right.host?.lowercased()
            && left.port == right.port
    }
}
