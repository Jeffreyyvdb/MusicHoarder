import Foundation

/// A coalesced change set between two consecutive library versions emitted on the `"changed"` event.
public struct DownloadDelta: Equatable, Sendable {
    public let version: Int
    public let baseVersion: Int
    public let fullSync: Bool
    public let songs: [DownloadSong]
    public let removedSongIds: [Int]
    public let collections: [DownloadCollection]?
    public let bytes: Int64
    public let waitsForWifi: Bool
    public let metered: Bool
    /// True when at least one cover artwork file arrived during this coalesced window.
    public let coverArrived: Bool

    public init(
        version: Int,
        baseVersion: Int,
        fullSync: Bool,
        songs: [DownloadSong],
        removedSongIds: [Int],
        collections: [DownloadCollection]?,
        bytes: Int64,
        waitsForWifi: Bool,
        coverArrived: Bool = false,
        metered: Bool = false
    ) {
        self.version = version
        self.baseVersion = baseVersion
        self.fullSync = fullSync
        self.songs = songs
        self.removedSongIds = removedSongIds
        self.collections = collections
        self.bytes = bytes
        self.waitsForWifi = waitsForWifi
        self.metered = metered
        self.coverArrived = coverArrived
    }
}

/// Accumulates O(K) download mutations on `DownloadCenter`'s serial queue between coalesced
/// `"changed"` notifications so active download ticks never serialize or transfer all N songs.
public final class DownloadDeltaAccumulator {
    /// Monotonic library version counter, incremented on every mutation.
    public private(set) var version: Int = 0
    /// Version at the start of the current un-drained delta window.
    public private(set) var baseVersion: Int = 0
    public private(set) var hasPendingChanges = false

    private var fullSync = false
    private var changedSongIds: Set<Int> = []
    private var removedSongIds: Set<Int> = []
    private var collectionsChanged = false
    private var coverArrived = false

    public init() {}

    /// Records a single song state/byte mutation in O(1) (the hot path for download completions).
    public func recordSongChanged(_ id: Int) {
        beginChange()
        guard !fullSync else { return }
        removedSongIds.remove(id)
        changedSongIds.insert(id)
    }

    /// Records a batch of song state mutations (e.g. `retryFailed`, `failAllWaiting`).
    public func recordSongsChanged<S: Sequence>(_ ids: S) where S.Element == Int {
        beginChange()
        guard !fullSync else { return }
        for id in ids {
            removedSongIds.remove(id)
            changedSongIds.insert(id)
        }
    }

    /// Records that a cover artwork file arrived on disk.
    public func recordCoverArrived() {
        beginChange()
        guard !fullSync else { return }
        coverArrived = true
    }

    /// Records a summary-only change such as `waitsForWifi` toggling.
    public func recordSummaryChanged() {
        beginChange()
    }

    /// Records structural changes from `keep`, `remove(collection:)`, or `remove(song:)`.
    public func recordStructuralChange(
        changedSongIds changed: Set<Int>,
        removedSongIds removed: Set<Int>,
        collectionsChanged: Bool
    ) {
        beginChange()
        guard !fullSync else { return }
        for id in changed {
            removedSongIds.remove(id)
            changedSongIds.insert(id)
        }
        for id in removed {
            changedSongIds.remove(id)
            removedSongIds.insert(id)
        }
        if collectionsChanged {
            self.collectionsChanged = true
        }
    }

    /// Records a full reset or owner switch; clients will fall back to a full `library()` sync.
    public func recordFullSync() {
        beginChange()
        fullSync = true
        changedSongIds.removeAll(keepingCapacity: true)
        removedSongIds.removeAll(keepingCapacity: true)
        collectionsChanged = false
        coverArrived = false
    }

    /// Advances the baseline to `version` and clears pending delta entries after a direct RPC
    /// (`open`, `library`, `keep`, `remove*`, `retryFailed`) returns the authoritative snapshot.
    public func markSynced() {
        baseVersion = version
        hasPendingChanges = false
        fullSync = false
        changedSongIds.removeAll(keepingCapacity: true)
        removedSongIds.removeAll(keepingCapacity: true)
        collectionsChanged = false
        coverArrived = false
    }

    /// Drains accumulated changes into an O(K) `DownloadDelta` without allocating a full snapshot.
    /// Returns `nil` when no mutations occurred since the last drain or `markSynced()`.
    public func drain(from store: DownloadStore?, waitsForWifi: Bool, metered: Bool = false) -> DownloadDelta? {
        guard hasPendingChanges else { return nil }
        let delta: DownloadDelta
        if !fullSync, let store {
            let songs = changedSongIds.sorted().compactMap { store.manifest.songs[$0] }
            let removed = removedSongIds.filter { store.manifest.songs[$0] == nil }.sorted()
            let collections: [DownloadCollection]? = collectionsChanged ? store.manifest.collections : nil
            delta = DownloadDelta(
                version: version,
                baseVersion: baseVersion,
                fullSync: false,
                songs: songs,
                removedSongIds: removed,
                collections: collections,
                bytes: store.readyBytes,
                waitsForWifi: waitsForWifi,
                coverArrived: coverArrived,
                metered: metered
            )
        } else {
            delta = DownloadDelta(
                version: version,
                baseVersion: baseVersion,
                fullSync: true,
                songs: [],
                removedSongIds: [],
                collections: nil,
                bytes: store?.readyBytes ?? 0,
                waitsForWifi: waitsForWifi,
                coverArrived: false,
                metered: metered
            )
        }
        markSynced()
        return delta
    }

    private func beginChange() {
        if !hasPendingChanges {
            baseVersion = version
            hasPendingChanges = true
        }
        version += 1
    }
}
