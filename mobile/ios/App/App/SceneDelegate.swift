import UIKit

/// SwiftUI owns the window (`App.swift`); this only reads what a cold start came with that
/// SwiftUI does not surface. It must not take `scene(_:openURLContexts:)` or `scene(_:continue:)`:
/// a scene delegate with either keeps `.onOpenURL` and `.onContinueUserActivity` from firing.
class SceneDelegate: UIResponder, UIWindowSceneDelegate {
    func scene(_ scene: UIScene, willConnectTo session: UISceneSession, options connectionOptions: UIScene.ConnectionOptions) {
        if let response = connectionOptions.notificationResponse {
            AppShell.shared.launched(from: response)
        }
    }
}
