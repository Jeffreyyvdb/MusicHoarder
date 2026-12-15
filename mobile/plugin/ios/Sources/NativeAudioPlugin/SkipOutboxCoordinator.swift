import Foundation
import WidgetBridge

/// Serializes all `SkipOutbox` disk reads and atomic writes onto a dedicated `.utility` background
/// queue so `AudioEngine` and `NativeAudioPlugin` never touch `skips.json` on the main thread.
final class SkipOutboxCoordinator {
    static let shared = SkipOutboxCoordinator()

    private let queue = DispatchQueue(label: "com.musichoarder.skips.io", qos: .utility)
    private let outbox: SkipOutbox?
    private let onIO: (() -> Void)?

    init(outbox: SkipOutbox? = SkipOutbox.forThisApp(), onIO: (() -> Void)? = nil) {
        self.outbox = outbox
        self.onIO = onIO
    }

    func pending(completion: @escaping ([[String: Any]]) -> Void) {
        queue.async { [outbox, onIO] in
            onIO?()
            let entries = outbox?.pending() ?? []
            DispatchQueue.main.async {
                completion(entries)
            }
        }
    }

    func append(
        songId: Int,
        accountId: String,
        position: Double?,
        source: String,
        at date: Date = Date(),
        id: String = UUID().uuidString.lowercased(),
        completion: ((String) -> Void)? = nil
    ) {
        queue.async { [outbox, onIO] in
            onIO?()
            let writtenId = outbox?.append(
                songId: songId,
                accountId: accountId,
                position: position,
                source: source,
                at: date,
                id: id
            ) ?? id
            if let completion {
                DispatchQueue.main.async {
                    completion(writtenId)
                }
            }
        }
    }

    func forget(ids: [String], completion: (() -> Void)? = nil) {
        queue.async { [outbox, onIO] in
            onIO?()
            outbox?.forget(ids: ids)
            if let completion {
                DispatchQueue.main.async(execute: completion)
            }
        }
    }

    func forgetAll(completion: (() -> Void)? = nil) {
        queue.async { [outbox, onIO] in
            onIO?()
            outbox?.forgetAll()
            if let completion {
                DispatchQueue.main.async(execute: completion)
            }
        }
    }

    /// Waits for all previously queued I/O to finish before invoking `completion` on main.
    func flush(completion: @escaping () -> Void) {
        queue.async {
            DispatchQueue.main.async(execute: completion)
        }
    }
}
