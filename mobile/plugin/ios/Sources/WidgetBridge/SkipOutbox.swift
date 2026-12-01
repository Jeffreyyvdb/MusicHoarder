import Foundation

/// The skips the audio engine recorded by itself and the page has not collected yet.
///
/// A Next on the lock screen goes to the page first. When the page is asleep the engine carries
/// it out, and the page will never know it happened: to the page the song simply ended. So the
/// engine writes the skip down here, and the page reads the file the next time it runs
/// (`frontend/src/lib/native/skips.ts`), sends the entries on and names the ones to forget.
///
/// One small JSON array, replaced whole on every change, so a force close leaves the old file or
/// the new one. It lives in the app's own Application Support and not in the App Group: the
/// widgets have no use for it. Used from the main thread only. It sits in this target because
/// this is the one without Capacitor, where it can be tested.
public struct SkipOutbox {
    /// The newest entries kept; older ones are dropped when another is added.
    public static let capacity = 500

    public let file: URL

    public init(file: URL) {
        self.file = file
    }

    /// The running app's outbox, or nil when the system gives the app no Application Support.
    public static func forThisApp() -> SkipOutbox? {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            .map { SkipOutbox(file: $0.appendingPathComponent("skips.json")) }
    }

    /// The entries as the page takes them: `id`, `songId`, `skippedAtMs`, `positionSeconds`
    /// (a number or null) and `source`.
    public func pending() -> [[String: Any]] {
        guard let data = try? Data(contentsOf: file),
              let entries = try? JSONSerialization.jsonObject(with: data) as? [[String: Any]]
        else { return [] }
        return entries
    }

    /// Write one skip down. `position` is left out of the entry when it is not a real second of
    /// the song. Returns the entry's id.
    @discardableResult
    public func append(songId: Int, position: Double?, source: String, at date: Date = Date(),
                       id: String = UUID().uuidString.lowercased()) -> String {
        var heard: Any = NSNull()
        if let position, position.isFinite, position >= 0 { heard = position }
        let entry: [String: Any] = [
            "id": id,
            "songId": songId,
            "skippedAtMs": Int64((date.timeIntervalSince1970 * 1000).rounded()),
            "positionSeconds": heard,
            "source": source
        ]
        replace(with: Array((pending() + [entry]).suffix(Self.capacity)))
        return id
    }

    /// Forget the entries with these ids, or every entry when `ids` is nil.
    public func clear(ids: [String]? = nil) {
        guard let ids else {
            try? FileManager.default.removeItem(at: file)
            return
        }
        let gone = Set(ids)
        let stored = pending()
        let kept = stored.filter { entry in
            guard let id = entry["id"] as? String else { return true }
            return !gone.contains(id)
        }
        if kept.count != stored.count { replace(with: kept) }
    }

    private func replace(with entries: [[String: Any]]) {
        guard let data = try? JSONSerialization.data(withJSONObject: entries) else { return }
        try? FileManager.default.createDirectory(
            at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? data.write(to: file, options: .atomic)
    }
}
