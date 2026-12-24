import Foundation

/// Whether a file that could not be saved means the phone is full.
///
/// `URLSession` reports `cannotWriteToFile` and `cannotCreateFile` for any trouble with its temporary
/// file, not only for a full disk. Taking the error's word for it stopped the whole queue and told
/// people with plenty of room to free some up, so the room that is left decides.
public enum DownloadSpace {
    /// Below this, the next lossless song may not fit, and the queue stops.
    public static let minimumFree: Int64 = 500_000_000
    /// With this much, songs that failed for space are worth another try without being asked.
    public static let roomAgain: Int64 = 2_000_000_000
    /// A partial file untouched for this long belongs to no transfer that is still to be handed over.
    static let leftoverAge: TimeInterval = 24 * 60 * 60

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
    /// resumed, which this app never does. Only for when no transfer is running. A finished one may
    /// still be waiting to be handed over, so recent files stay, unless `nothingWaiting`: then no
    /// song is left that could want one. Returns how many were removed.
    @discardableResult
    public static func removeLeftovers(inCaches caches: URL, nothingWaiting: Bool, now: Date = Date()) -> Int {
        let root = caches.appendingPathComponent("com.apple.nsurlsessiond/Downloads", isDirectory: true)
        return removePartialFiles(in: root, ofAnyAge: nothingWaiting, now: now)
    }

    /// The same for the app's temporary folder, where iOS moves the partial files of a transfer that
    /// was cut off with the app, and where transfers outside the background session write theirs.
    @discardableResult
    public static func removeLeftovers(inTemporary folder: URL, nothingWaiting: Bool, now: Date = Date()) -> Int {
        removePartialFiles(in: folder, ofAnyAge: nothingWaiting, now: now)
    }

    private static func removePartialFiles(in root: URL, ofAnyAge: Bool, now: Date) -> Int {
        guard let files = FileManager.default.enumerator(at: root, includingPropertiesForKeys: [.contentModificationDateKey])
        else { return 0 }
        var removed = 0
        for case let file as URL in files
        where file.lastPathComponent.hasPrefix("CFNetworkDownload_") && file.pathExtension == "tmp" {
            if !ofAnyAge {
                let changed = try? file.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate
                guard let changed, now.timeIntervalSince(changed) > leftoverAge else { continue }
            }
            if (try? FileManager.default.removeItem(at: file)) != nil { removed += 1 }
        }
        return removed
    }
}
