import Foundation

public struct SkipOutbox {
    public static let capacity = 500

    public let file: URL

    public init(file: URL) {
        self.file = file
    }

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

    @discardableResult
    public func append(songId: Int, accountId: String, position: Double?, source: String, at date: Date = Date(),
                       id: String = UUID().uuidString.lowercased()) -> String {
        var heard: Any = NSNull()
        if let position, position.isFinite, position >= 0 { heard = position }
        let entry: [String: Any] = [
            "id": id,
            "songId": songId,
            "accountId": accountId,
            "skippedAtMs": Int64((date.timeIntervalSince1970 * 1000).rounded()),
            "positionSeconds": heard,
            "source": source
        ]
        replace(with: Array((pending() + [entry]).suffix(Self.capacity)))
        return id
    }

    public func forget(ids: [String]) {
        let gone = Set(ids)
        let stored = pending()
        let kept = stored.filter { entry in
            guard let id = entry["id"] as? String else { return true }
            return !gone.contains(id)
        }
        if kept.count != stored.count { replace(with: kept) }
    }

    public func forgetAll() {
        try? FileManager.default.removeItem(at: file)
    }

    private func replace(with entries: [[String: Any]]) {
        guard let data = try? JSONSerialization.data(withJSONObject: entries) else { return }
        try? FileManager.default.createDirectory(
            at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? data.write(to: file, options: .atomic)
    }
}
