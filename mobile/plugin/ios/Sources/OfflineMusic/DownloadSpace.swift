import Foundation

/// Whether a file that could not be saved means the phone is full.
///
/// `URLSession` reports `cannotWriteToFile` and `cannotCreateFile` for any trouble with its temporary
/// file, not only for a full disk. Taking the error's word for it stopped the whole queue and told
/// people with plenty of room to free some up, so the room that is left decides.
public enum DownloadSpace {
    /// Below this, the next lossless song may not fit, and the queue stops.
    public static let minimumFree: Int64 = 500_000_000

    /// Whether a transfer's error is about saving the file on the phone rather than fetching it.
    public static func isSaveError(_ error: Error) -> Bool {
        let code = (error as? URLError)?.code
        return code == .cannotWriteToFile || code == .cannotCreateFile || DownloadStore.isOutOfSpaceError(error)
    }

    /// `freeBytes` is nil when iOS does not say; then only an outright "no space left" counts.
    public static func isFull(after error: Error, freeBytes: Int64?) -> Bool {
        guard let freeBytes else { return DownloadStore.isOutOfSpaceError(error) }
        return freeBytes < minimumFree
    }

    /// Removes the partial files of transfers that failed. iOS keeps them so a transfer can be
    /// resumed, which this app never does. Only for when no transfer is running. Returns how many
    /// were removed.
    @discardableResult
    public static func removeLeftovers(inCaches caches: URL) -> Int {
        let root = caches.appendingPathComponent("com.apple.nsurlsessiond/Downloads", isDirectory: true)
        guard let files = FileManager.default.enumerator(at: root, includingPropertiesForKeys: nil) else { return 0 }
        var removed = 0
        for case let file as URL in files
        where file.lastPathComponent.hasPrefix("CFNetworkDownload_") && file.pathExtension == "tmp" {
            if (try? FileManager.default.removeItem(at: file)) != nil { removed += 1 }
        }
        return removed
    }
}
