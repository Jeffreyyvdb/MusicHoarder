import Capacitor
import Foundation
import UIKit
import UserNotifications

/// The page's side of the app's notifications. A web view has no Web Push, so the app registers
/// with Apple's push service (APNs) itself and hands the page its device token, which the page
/// saves on the server it is signed in to. A plugin of its own, and not Capacitor's
/// `PushNotifications`, so a page can tell a build that has it by whether `Push` exists, and so
/// the app carries only the four calls the page uses.
///
/// The web side is `frontend/src/lib/native/push.ts`. There is no Android twin: that shell has no
/// `Push` plugin, and the page treats it as a device that cannot be notified.
/// One protocol: add methods and fields, never rename or remove them.
@objc(PushPlugin)
public class PushPlugin: CAPPlugin, CAPBridgedPlugin, NotificationHandlerProtocol {
    public let identifier = "PushPlugin"
    public let jsName = "Push"
    public let pluginMethods: [CAPPluginMethod] = [
        CAPPluginMethod(name: "status", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "register", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "setBadge", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "takeOpened", returnType: CAPPluginReturnPromise)
    ]

    /// Posted by the app's AppShell (App.swift) with the `UNNotificationResponse` a cold start came
    /// with, under the same name: change both together.
    static let launchedFromNotification = Notification.Name("MusicHoarderNotificationOpened")

    /// APNs answers within a second or two when it answers at all; without a network it never
    /// does, and a page must not wait on a promise forever.
    private static let registrationTimeout: TimeInterval = 20

    /// Which of Apple's two push services a token from this build belongs to. A guess from how
    /// the build was made: the server tries the other one when APNs refuses the token.
    #if DEBUG
    private static let environment = "development"
    #else
    private static let environment = "production"
    #endif

    /// The `register` calls waiting for the token. Only touched on the main queue.
    private var waiting: [CAPPluginCall] = []
    private var observers: [NSObjectProtocol] = []

    override public func load() {
        // The bridge's router is the notification centre's delegate; it sends remote
        // notifications to this handler (shown while the app is open, and tapped).
        bridge?.notificationRouter.pushNotificationHandler = self
        DispatchQueue.main.async {
            OpenedMailbox.shared.onPut = { [weak self] in
                self?.notifyListeners("opened", data: [:])
            }
        }
        let center = NotificationCenter.default
        observers = [
            // The app's AppDelegate posts these two when iOS answers `registerForRemoteNotifications`.
            center.addObserver(
                forName: .capacitorDidRegisterForRemoteNotifications, object: nil, queue: .main
            ) { [weak self] notification in
                self?.finishRegistration(token: notification.object as? Data, error: nil)
            },
            center.addObserver(
                forName: .capacitorDidFailToRegisterForRemoteNotifications, object: nil, queue: .main
            ) { [weak self] notification in
                self?.finishRegistration(token: nil, error: notification.object as? Error)
            },
            center.addObserver(
                forName: Self.launchedFromNotification, object: nil, queue: .main
            ) { notification in
                if let response = notification.object as? UNNotificationResponse {
                    Self.keep(response)
                }
            }
        ]
    }

    deinit {
        observers.forEach { NotificationCenter.default.removeObserver($0) }
    }

    // MARK: - Methods

    /// `{ permission: "granted" | "denied" | "prompt", bundleId }`. Never prompts. The bundle id
    /// lets the page tell, before it asks for anything, whether its server pushes to this build.
    @objc func status(_ call: CAPPluginCall) {
        UNUserNotificationCenter.current().getNotificationSettings { settings in
            call.resolve([
                "permission": Self.permission(settings.authorizationStatus),
                "bundleId": Bundle.main.bundleIdentifier ?? NSNull()
            ])
        }
    }

    /// Ask for permission if it was never decided, then register with APNs.
    /// `{ permission: "denied" }` when refused, else
    /// `{ permission: "granted", token: hex, environment: "production" | "development", bundleId }`
    /// once the token arrives. Rejected (`registration_failed`, `timeout`) when it does not.
    @objc func register(_ call: CAPPluginCall) {
        let center = UNUserNotificationCenter.current()
        center.getNotificationSettings { settings in
            switch settings.authorizationStatus {
            case .denied:
                call.resolve(["permission": "denied"])
            case .notDetermined:
                center.requestAuthorization(options: [.alert, .badge, .sound]) { granted, _ in
                    if granted {
                        self.registerWithApns(call)
                    } else {
                        call.resolve(["permission": "denied"])
                    }
                }
            default:
                self.registerWithApns(call)
            }
        }
    }

    /// `{ count }`: the number on the app's icon; 0 clears it.
    @objc func setBadge(_ call: CAPPluginCall) {
        let count = max(0, call.getInt("count") ?? 0)
        DispatchQueue.main.async {
            if #available(iOS 16.0, *) {
                UNUserNotificationCenter.current().setBadgeCount(count, withCompletionHandler: nil)
            } else {
                UIApplication.shared.applicationIconBadgeNumber = count
            }
            call.resolve()
        }
    }

    /// `{ url: string | null, userId: string | null }`: where the last tapped notification
    /// leads and the account it was for, once. The same tap is never handed over twice.
    @objc func takeOpened(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            let opened = OpenedMailbox.shared.take()
            call.resolve([
                "url": opened?.url ?? NSNull(),
                "userId": opened?.userId ?? NSNull()
            ])
        }
    }

    // MARK: - Registration

    private static func permission(_ status: UNAuthorizationStatus) -> String {
        switch status {
        case .notDetermined:
            return "prompt"
        case .denied:
            return "denied"
        default:
            // Provisional and ephemeral permission deliver too.
            return "granted"
        }
    }

    /// Several calls may wait at once (two pages, a retry): iOS answers once, for all of them.
    private func registerWithApns(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            self.waiting.append(call)
            UIApplication.shared.registerForRemoteNotifications()
            DispatchQueue.main.asyncAfter(deadline: .now() + Self.registrationTimeout) { [weak self] in
                guard let self, let index = self.waiting.firstIndex(where: { $0 === call }) else { return }
                self.waiting.remove(at: index)
                call.reject("Apple's push service did not answer.", "timeout")
            }
        }
    }

    private func finishRegistration(token: Data?, error: Error?) {
        let calls = waiting
        waiting = []
        guard let token else {
            let message = error?.localizedDescription ?? "The app could not register for notifications."
            calls.forEach { $0.reject(message, "registration_failed") }
            return
        }
        let hex = token.map { String(format: "%02x", $0) }.joined()
        for call in calls {
            call.resolve([
                "permission": "granted",
                "token": hex,
                "environment": Self.environment,
                "bundleId": Bundle.main.bundleIdentifier ?? NSNull()
            ])
        }
    }

    // MARK: - NotificationHandlerProtocol

    /// A notification that arrives while the app is open is shown like any other: the server
    /// already holds back a chat message the person has read.
    public func willPresent(notification: UNNotification) -> UNNotificationPresentationOptions {
        [.banner, .list, .sound, .badge]
    }

    public func didReceive(response: UNNotificationResponse) {
        Self.keep(response)
    }

    /// Keep where a tapped notification leads for the page to take: nothing is loaded here, so
    /// a running app is spared a reload and the page decides whether the path is one of its own.
    private static func keep(_ response: UNNotificationResponse) {
        guard response.actionIdentifier == UNNotificationDefaultActionIdentifier,
              let url = response.notification.request.content.userInfo["url"] as? String
        else { return }
        let userId = response.notification.request.content.userInfo["userId"] as? String
        DispatchQueue.main.async {
            OpenedMailbox.shared.put(OpenedNotification(url: url, userId: userId))
        }
    }
}

struct OpenedNotification {
    let url: String
    let userId: String?
}

/// Where the last tapped notification leads, until the page takes it. A tap can start the app,
/// so it arrives before any page is there to hear of it; shared rather than the plugin's own, so
/// it survives the web view being built again. Only touched on the main queue.
final class OpenedMailbox {
    static let shared = OpenedMailbox()
    /// A tap nobody took in this long is dropped: a page from before this plugin never takes
    /// one, and the app must not jump somewhere long after the tap. Longer than a widget's 30
    /// seconds, since a cold start has to load the page from the server first.
    static let lifetime: TimeInterval = 60

    /// Called after `put`, so the plugin can nudge a page that is already running.
    var onPut: (() -> Void)?

    private var pending: (opened: OpenedNotification, at: Date)?

    /// The latest tap wins.
    func put(_ opened: OpenedNotification, now: Date = Date()) {
        pending = (opened, now)
        onPut?()
    }

    /// The pending tap, once: a second call returns nil.
    func take(now: Date = Date()) -> OpenedNotification? {
        defer { pending = nil }
        guard let pending, now.timeIntervalSince(pending.at) <= Self.lifetime else { return nil }
        return pending.opened
    }
}
