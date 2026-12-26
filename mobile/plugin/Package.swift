// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "MusichoarderNativeAudio",
    platforms: [.iOS(.v16)],
    products: [
        .library(name: "MusichoarderNativeAudio", targets: ["NativeAudioPlugin"]),
        // What the Home Screen widgets and the app share. The widget extension links this alone:
        // the plugin target needs Capacitor, which an extension must not load.
        .library(name: "MusichoarderWidgetBridge", targets: ["WidgetBridge"])
    ],
    dependencies: [
        .package(name: "capacitor-ios", path: "../ios/App/CapApp-SPM/symlinks/capacitor-ios")
    ],
    targets: [
        .target(
            name: "WidgetBridge",
            path: "ios/Sources/WidgetBridge"
        ),
        // The music kept on the device, as far as it needs no Capacitor and no network: what is
        // kept for whom, and where. Apart from the plugin so it can be tested.
        .target(
            name: "OfflineMusic",
            path: "ios/Sources/OfflineMusic"
        ),
        .target(
            name: "NativeAudioPlugin",
            dependencies: [
                "WidgetBridge",
                "OfflineMusic",
                .product(name: "Capacitor", package: "capacitor-ios")
            ],
            path: "ios/Sources/NativeAudioPlugin",
            resources: [.copy("PrivacyInfo.xcprivacy")]
        ),
        .testTarget(
            name: "WidgetBridgeTests",
            dependencies: ["WidgetBridge"],
            path: "ios/Tests/WidgetBridgeTests"
        ),
        .testTarget(
            name: "OfflineMusicTests",
            dependencies: ["OfflineMusic"],
            path: "ios/Tests/OfflineMusicTests"
        ),
        .testTarget(
            name: "NativeAudioPluginTests",
            dependencies: [
                "NativeAudioPlugin",
                "OfflineMusic",
                "WidgetBridge",
                .product(name: "Capacitor", package: "capacitor-ios")
            ],
            path: "ios/Tests/NativeAudioPluginTests"
        )
    ]
)
