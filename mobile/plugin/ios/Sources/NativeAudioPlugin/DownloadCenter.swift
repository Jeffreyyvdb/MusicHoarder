import Foundation
import Network
import OfflineMusic
import UIKit

/// Fetches what the active account's `DownloadStore` is waiting for, and answers the player's
/// question whether a track is on the device.
///
/// The transfers belong to a background `URLSession`: iOS carries them on with the phone locked or
/// the app suspended, and hands over what finished when the app next runs. One session with one
/// identifier per process, so this is shared, while the plugin that drives it is built again with
/// each web view. All store I/O and session delegate callbacks run on a dedicated serial
/// background queue; main-thread readers (`AudioEngine`, `DownloadsPlugin`) query a lock-protected
/// lookup index in O(1) without touching disk or retaining full snapshots.
final class DownloadCenter: NSObject, URLSessionDownloadDelegate {
    static let shared = DownloadCenter()
    /// Songs arrived on the device, or left it. Posted on the main thread.
    static let filesChanged = Notification.Name("MusicHoarderDownloadedFilesChanged")

    struct Policy: Equatable, Sendable {
        let allowCellular: Bool
        let storageCapBytes: Int64
    }

    private static let sessionIdentifier = "com.musichoarder.downloads"
    private static let cellularSessionIdentifier = "com.musichoarder.downloads.cellular"
    private static let ownerKey = "MusicHoarderDownloadsOwner"
    private static let allowCellularKey = "MusicHoarderDownloadsAllowCellular"
    private static let storageCapBytesKey = "MusicHoarderDownloadsStorageCapBytes"
    /// An error of the server's own (a restart, a slow disk), or a file the phone could not save
    /// though it has room, is tried again this often per song.
    private static let serverRetries = 2
    /// How long finished songs wait for one manifest write (or for `DownloadStore`'s count). Their
    /// files are on disk already, and the store finds them after a kill.
    private static let manifestFlushDelay: TimeInterval = 30
    /// A failed song leaves no file to find, so it is written down soon.
    private static let failureFlushDelay: TimeInterval = 1
    /// Coalesce rapid song-completion `filesChanged` notifications matching `DownloadsPlugin.announceChange()`.
    private static let filesChangedDelay: TimeInterval = 0.3

    /// Serial background queue isolating all `DownloadStore` disk I/O and transfer bookkeeping.
    private let queue = DispatchQueue(label: "com.musichoarder.downloads.io", qos: .utility)
    private lazy var delegateQueue: OperationQueue = {
        let opQueue = OperationQueue()
        opQueue.name = "com.musichoarder.downloads.session"
        opQueue.maxConcurrentOperationCount = 1
        opQueue.underlyingQueue = queue
        return opQueue
    }()

    /// Lock protecting the lightweight lookup index for O(1) main-thread reads without retaining
    /// `DownloadStore`'s dictionaries or materializing `DownloadSnapshot` on every transfer.
    private let snapshotLock = NSLock()
    private var indexedOwner: String?
    private var indexedHasLibrary = false
    private var indexedReadyAudioByURL: [String: URL] = [:]
    private var indexedArtByCoverURL: [String: URL] = [:]

    // All mutable state below is accessed exclusively on `queue`.
    private var store: DownloadStore?
    private var allowCellular: Bool
    private var storageCapBytes: Int64
    private var currentlyPlayingURL: String?
    private var activeBatchSongIds: Set<Int> = []
    private lazy var media = OfflineMediaSync(
        queue: queue,
        delegateQueue: delegateQueue,
        allowsCellular: allowCellular
    ) { [weak self] in
        self?.drainPendingOnQueue()
    }
    private var parent: URL?
    private var onChange: (() -> Void)?
    /// The web view's cookies that belong to a URL: the session cookie authorises a stream.
    private var cookies: ((@escaping ([HTTPCookie]) -> Void) -> Void)?
    private var cachedCookies: [HTTPCookie]?
    /// Generation of an in-flight cookie fetch; a bump on detach/open lets the new server fetch immediately.
    private var cookieFetchGeneration: UInt64?
    /// Incremented on every store detach or owner switch so stale async callbacks are ignored.
    private var generation: UInt64 = 0
    private var serverObserver: NSObjectProtocol?

    private lazy var wifiSession: URLSession = Self.makeBackgroundSession(
        identifier: Self.sessionIdentifier,
        allowsCellular: false,
        delegate: self,
        delegateQueue: delegateQueue
    )

    private lazy var cellularSession: URLSession = Self.makeBackgroundSession(
        identifier: Self.cellularSessionIdentifier,
        allowsCellular: true,
        delegate: self,
        delegateQueue: delegateQueue
    )

    private var session: URLSession {
        allowCellular ? cellularSession : wifiSession
    }

    private static func makeBackgroundSession(
        identifier: String,
        allowsCellular: Bool,
        delegate: URLSessionDownloadDelegate,
        delegateQueue: OperationQueue
    ) -> URLSession {
        let config = URLSessionConfiguration.background(withIdentifier: identifier)
        config.allowsCellularAccess = allowsCellular
        config.httpMaximumConnectionsPerHost = 3
        config.httpShouldSetCookies = false
        config.httpCookieAcceptPolicy = .never
        config.sessionSendsLaunchEvents = false
        return URLSession(configuration: config, delegate: delegate, delegateQueue: delegateQueue)
    }

    /// The transfer each job is waiting for. An answer from any other one is an old one's.
    private var active: [DownloadJob: URLSessionTask] = [:]
    /// Bounded to `defaultMaxConcurrent` (6) so the session pipeline stays full without submitting
    /// every waiting song at once. Because `sessionSendsLaunchEvents` is false, batches beyond the
    /// active window start when the user returns to the app.
    private var scheduler = DownloadScheduler(maxConcurrent: DownloadScheduler.defaultMaxConcurrent)
    private var retries: [DownloadJob: Int] = [:]
    /// Holds the whole queue back while the server says it is busy.
    private var backoff = DownloadBackoff()
    /// Starts the queue again when the current pause runs out.
    private var pauseEnd: DispatchWorkItem?
    private let network = NWPathMonitor()
    /// Whether the phone is currently on a cellular-only connection (no Wi-Fi).
    private var onCellularOnly = false
    /// Only mobile data is there to fetch with, and cellular downloads are disabled.
    private var waitsForWifi = false
    /// Tracks monotonic library versions and O(K) changed song/collection deltas on `queue`.
    private let deltaAccumulator = DownloadDeltaAccumulator()
    /// Pending coalesced manifest flush scheduled on `queue`.
    private var manifestFlushWorkItem: DispatchWorkItem?
    private var manifestFlushDue = DispatchTime.distantFuture
    /// Background task keeping the process alive while flushing `manifest.json` on background entry.
    private var backgroundFlushTask: UIBackgroundTaskIdentifier = .invalid
    /// Coalesces rapid `filesChanged` notifications on the main thread during bulk completions.
    private let filesChangedCoalescer = NotificationCoalescer(delay: DownloadCenter.filesChangedDelay, queue: .main) {
        NotificationCenter.default.post(name: DownloadCenter.filesChanged, object: nil)
    }

    override private init() {
        allowCellular = UserDefaults.standard.bool(forKey: Self.allowCellularKey)
        storageCapBytes = max(0, Int64(UserDefaults.standard.integer(forKey: Self.storageCapBytesKey)))
        if let storedCap = UserDefaults.standard.object(forKey: Self.storageCapBytesKey) as? NSNumber {
            storageCapBytes = max(0, storedCap.int64Value)
        }
        super.init()
        let nc = NotificationCenter.default
        nc.addObserver(self, selector: #selector(handleAppWillResignActive),
                       name: UIApplication.willResignActiveNotification, object: nil)
        nc.addObserver(self, selector: #selector(handleAppDidEnterBackground),
                       name: UIApplication.didEnterBackgroundNotification, object: nil)
        nc.addObserver(self, selector: #selector(handleAppWillTerminate),
                       name: UIApplication.willTerminateNotification, object: nil)
        serverObserver = nc.addObserver(
            forName: ShellServerPlugin.changedNotification, object: nil, queue: nil
        ) { [weak self] _ in
            self?.detach()
        }
        queue.async { [weak self] in
            guard let self else { return }
            self.parent = DownloadStore.parentForThisApp()
            if let owner = UserDefaults.standard.string(forKey: Self.ownerKey),
               let serverRaw = UserDefaults.standard.string(forKey: ShellServerPlugin.storageKey),
               let serverURL = URL(string: serverRaw),
               DownloadStore.owner(owner, matchesServerOrigin: serverURL),
               let parent = self.parent {
                self.openStore(parent: parent, owner: owner)
            }
        }
        network.pathUpdateHandler = { [weak self] path in
            guard let self else { return }
            let wifi = path.status == .satisfied && path.usesInterfaceType(.wifi)
            let cellular = path.status == .satisfied && path.usesInterfaceType(.cellular)
            self.media.setNetwork(wifi: wifi, cellular: cellular)
            if self.media.hasPendingToStart { self.drainPendingOnQueue() }
            let cellularOnly = cellular && !wifi
            let waits = !self.allowCellular && cellularOnly
            guard cellularOnly != self.onCellularOnly || waits != self.waitsForWifi else { return }
            self.onCellularOnly = cellularOnly
            self.waitsForWifi = waits
            self.deltaAccumulator.recordSummaryChanged()
            self.notifyChange()
        }
        network.start(queue: queue)
    }

    deinit {
        NotificationCenter.default.removeObserver(self)
        if let serverObserver {
            NotificationCenter.default.removeObserver(serverObserver)
        }
    }

    /// Registers plugin callbacks without racing against background queue readers.
    func setCallbacks(
        onChange: (() -> Void)?,
        cookies: ((@escaping ([HTTPCookie]) -> Void) -> Void)?
    ) {
        queue.async { [weak self] in
            guard let self else { return }
            self.onChange = onChange
            self.cookies = cookies
        }
    }

    /// Verifies the active or persisted download owner against the attached web view's server
    /// origin, opening the persisted store only when it matches and detaching any mismatch.
    func attach(serverURL: URL?) {
        queue.async { [weak self] in
            guard let self else { return }
            if let store = self.store {
                if !DownloadStore.owner(store.owner, matchesServerOrigin: serverURL) {
                    self.detachOnQueue()
                }
                return
            }
            guard let owner = UserDefaults.standard.string(forKey: Self.ownerKey) else { return }
            if DownloadStore.owner(owner, matchesServerOrigin: serverURL), let parent = self.parent {
                self.openStore(parent: parent, owner: owner)
            } else {
                self.detachOnQueue()
            }
        }
    }

    /// Detaches the active store and cancels all active and pending transfers without deleting
    /// downloaded files on disk, so signing back in to the original server can reuse them.
    func detach() {
        queue.async { [weak self] in
            self?.detachOnQueue()
        }
    }

    private func detachOnQueue() {
        flushManifestIfNeeded()
        generation &+= 1
        let detachedGeneration = generation
        for task in active.values { task.cancel() }
        active.removeAll()
        forgetRetries()
        cachedCookies = nil
        scheduler.halt()
        media.reset()
        store = nil
        UserDefaults.standard.removeObject(forKey: Self.ownerKey)
        deltaAccumulator.recordFullSync()
        syncLookupIndex()
        postFilesChanged(immediate: true)
        notifyChange()
        session.getAllTasks { [weak self] tasks in
            self?.queue.async {
                guard let self, self.generation == detachedGeneration else { return }
                for task in tasks { task.cancel() }
            }
        }
    }

    /// Take over the transfers of an earlier start, and what they finished since. Starts none: until
    /// a page has loaded, the web view may not have its cookies yet, and `open` follows that.
    func wake() {
        queue.async { [weak self] in
            _ = self?.session
        }
    }

    // MARK: - What the page asks for

    /// This account is the one signed in. Picks up whatever an earlier start left unfinished.
    /// Invokes `completion` on `queue` (off `DispatchQueue.main`) so payload assembly stays off main.
    func open(owner: String, completion: @escaping (DownloadSnapshot) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            var anotherStore = false
            if self.store?.owner != owner || self.store?.offlineAccessRevoked == true, let parent = self.parent {
                anotherStore = true
                self.flushManifestIfNeeded()
                self.generation &+= 1
                for task in self.active.values { task.cancel() }
                self.active.removeAll()
                self.forgetRetries()
                self.cachedCookies = nil
                self.scheduler.halt()
                self.media.reset()
                self.store = DownloadStore(parent: parent, owner: owner)
                self.scheduleManifestFlushIfNeeded()
                UserDefaults.standard.set(owner, forKey: Self.ownerKey)
                self.deltaAccumulator.recordFullSync()
            }
            // Signed in again: what stopped at the sign-in page can go on.
            let authFailedIds = self.store?.manifest.songs.values
                .filter { $0.state == .failed && $0.failure == .auth }
                .map(\.id) ?? []
            if ((try? self.store?.retryFailed(only: .auth)) ?? 0) > 0 {
                self.deltaAccumulator.recordSongsChanged(authFailedIds)
                self.scheduleManifestFlushIfNeeded()
            }
            self.retrySpaceFailuresIfThereIsRoom()
            self.syncLookupIndex()
            // The player looks the files up in the index, so it hears of them after that.
            if anotherStore { self.postFilesChanged(immediate: true) }
            let snap = self.makeSnapshot()
            self.deltaAccumulator.markSynced()
            self.resumeOnQueue()
            completion(snap)
        }
    }

    /// What is on the device. Asked on `queue`, so a page that loads before the store has been read
    /// from disk gets the answer after it, not an empty library. Invokes `completion` on `queue`.
    func library(completion: @escaping (DownloadSnapshot) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            let snap = self.makeSnapshot()
            self.deltaAccumulator.markSynced()
            completion(snap)
        }
    }

    func offlineLibrary(serverURL: URL?, completion: @escaping ((owner: String, json: String)?) -> Void) {
        queue.async {
            guard let store = self.store, DownloadStore.owner(store.owner, matchesServerOrigin: serverURL),
                  let json = store.offlineLibrary() else { return completion(nil) }
            completion((store.owner, json))
        }
    }

    func offlineMedia(owner: String, serverURL: URL?, id: Int, completion: @escaping (OfflineMedia?) -> Void) {
        queue.async {
            guard let store = self.store, store.allowsOfflineAccess(owner: owner, serverURL: serverURL)
            else { return completion(nil) }
            completion(store.offlineMedia(song: id))
        }
    }

    enum OfflineChange {
        case save(String)
        case clear
        case sync(lyrics: Bool, videos: Bool)
    }

    func changeOfflineData(
        _ change: OfflineChange, owner: String, serverURL: URL?, completion: @escaping (Result<Void, Error>) -> Void
    ) {
        queue.async {
            guard let store = self.store, store.owner == owner,
                  DownloadStore.owner(owner, matchesServerOrigin: serverURL) else {
                return completion(.failure(CocoaError(.fileWriteNoPermission)))
            }
            do {
                switch change {
                case .save(let json):
                    try store.saveOfflineLibrary(json)
                    self.syncLookupIndex()
                case .clear:
                    self.media.reset()
                    UserDefaults.standard.removeObject(forKey: Self.ownerKey)
                    defer { self.syncLookupIndex() }
                    try store.clearOfflineLibrary()
                case .sync(let lyrics, let videos):
                    try self.media.reconcile(store: store, lyrics: lyrics, videos: videos)
                    self.cachedCookies = nil
                    self.drainPendingOnQueue()
                }
                completion(.success(()))
            } catch {
                completion(.failure(error))
            }
        }
    }

    /// Records the currently playing track URL so LRU eviction never removes it and updates its
    /// last-used timestamp in the download store.
    func setCurrentlyPlaying(url: URL?) {
        let absolute = url?.absoluteString
        queue.async { [weak self] in
            guard let self else { return }
            self.currentlyPlayingURL = absolute
            if let absolute, (try? self.store?.touch(url: absolute)) == true {
                self.scheduleManifestFlushIfNeeded()
            }
        }
    }

    func policy(completion: @escaping (Policy) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            completion(Policy(allowCellular: self.allowCellular, storageCapBytes: self.storageCapBytes))
        }
    }

    func setPolicy(
        allowCellular nextCellular: Bool?,
        storageCapBytes nextCap: Int64?,
        completion: @escaping (Policy) -> Void
    ) {
        queue.async { [weak self] in
            guard let self else { return }
            var changed = false
            var shouldResume = false

            if let nextCellular, nextCellular != self.allowCellular {
                for task in self.active.values { task.cancel() }
                self.active.removeAll()
                self.scheduler.halt()
                self.allowCellular = nextCellular
                UserDefaults.standard.set(nextCellular, forKey: Self.allowCellularKey)
                self.media.setAllowsCellular(nextCellular)
                let waits = !self.allowCellular && self.onCellularOnly
                if waits != self.waitsForWifi {
                    self.waitsForWifi = waits
                }
                self.deltaAccumulator.recordSummaryChanged()
                changed = true
                shouldResume = true
            }

            if let nextCap {
                let normalizedCap = max(0, nextCap)
                if normalizedCap != self.storageCapBytes {
                    self.storageCapBytes = normalizedCap
                    UserDefaults.standard.set(NSNumber(value: normalizedCap), forKey: Self.storageCapBytesKey)
                    if self.evictIfNeeded() {
                        changed = true
                    }
                }
            }

            if changed { self.notifyChange() }
            if shouldResume { self.resumeOnQueue() }
            completion(Policy(allowCellular: self.allowCellular, storageCapBytes: self.storageCapBytes))
        }
    }

    /// Drains the accumulated O(K) delta on `queue` and invokes `completion` on `queue` (off main).
    func drainDelta(completion: @escaping (DownloadDelta?) -> Void) {
        queue.async { [weak self] in
            guard let self else {
                completion(nil)
                return
            }
            let delta = self.deltaAccumulator.drain(
                from: self.store,
                waitsForWifi: self.waitsForWifi,
                metered: self.onCellularOnly
            )
            completion(delta)
        }
    }

    func keep(
        _ collection: DownloadCollection,
        songs: [DownloadSong],
        appending: Bool,
        completion: @escaping (Result<DownloadSnapshot, Error>) -> Void
    ) {
        queue.async { [weak self] in
            guard let self else { return }
            self.forgetRetries() // asked for again, by hand
            let previousSongIds = Set(self.store?.manifest.songs.keys.map { $0 } ?? [])
            do {
                try self.store?.keep(collection, songs: songs, appending: appending)
            } catch {
                if let store = self.store { self.media.prune(store: store) }
                self.deltaAccumulator.recordFullSync()
                self.syncLookupIndex()
                self.notifyChange()
                completion(.failure(error))
                return
            }
            if let store = self.store { self.media.prune(store: store) }
            self.activeBatchSongIds = Set(songs.map(\.id))
            _ = self.evictIfNeeded()
            let currentSongIds = Set(self.store?.manifest.songs.keys.map { $0 } ?? [])
            let removed = previousSongIds.subtracting(currentSongIds)
            let changed = Set(songs.map(\.id)).intersection(currentSongIds)
            self.deltaAccumulator.recordStructuralChange(
                changedSongIds: changed,
                removedSongIds: removed,
                collectionsChanged: true
            )
            self.scheduleManifestFlushIfNeeded()
            self.syncLookupIndex()
            if !removed.isEmpty { self.postFilesChanged(immediate: true) } // one may be queued
            let snap = self.makeSnapshot()
            self.deltaAccumulator.markSynced()
            self.resumeOnQueue()
            completion(.success(snap))
        }
    }

    func retryFailed(as wanted: [DownloadSong], completion: @escaping (Result<DownloadSnapshot, Error>) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            self.forgetRetries()
            let failedIds = self.store?.manifest.songs.values
                .filter { $0.state == .failed }
                .map(\.id) ?? []
            do {
                try self.store?.retryFailed(as: wanted)
            } catch {
                self.deltaAccumulator.recordFullSync()
                self.notifyChange()
                completion(.failure(error))
                return
            }
            if !failedIds.isEmpty {
                self.deltaAccumulator.recordSongsChanged(failedIds)
            }
            self.scheduleManifestFlushIfNeeded()
            let snap = self.makeSnapshot()
            self.deltaAccumulator.markSynced()
            self.resumeOnQueue()
            completion(.success(snap))
        }
    }

    func remove(collection id: String, completion: @escaping (Result<DownloadSnapshot, Error>) -> Void) {
        removeSongs({ try $0.remove(collection: id) }, completion: completion)
    }

    func remove(song id: Int, completion: @escaping (Result<DownloadSnapshot, Error>) -> Void) {
        removeSongs({ try $0.remove(song: id) }, completion: completion)
    }

    private func removeSongs(
        _ remove: @escaping (DownloadStore) throws -> Void,
        completion: @escaping (Result<DownloadSnapshot, Error>) -> Void
    ) {
        queue.async { [weak self] in
            guard let self else { return }
            let previousSongIds = Set(self.store?.manifest.songs.keys.map { $0 } ?? [])
            var saveError: Error?
            do {
                if let store = self.store { try remove(store) }
            } catch {
                saveError = error
            }
            let currentSongIds = Set(self.store?.manifest.songs.keys.map { $0 } ?? [])
            let removed = previousSongIds.subtracting(currentSongIds)
            self.deltaAccumulator.recordStructuralChange(
                changedSongIds: [],
                removedSongIds: removed,
                collectionsChanged: true
            )
            self.scheduleManifestFlushIfNeeded()
            self.cancelUnwanted()
            self.syncLookupIndex()
            self.postFilesChanged(immediate: true)
            if let saveError {
                self.notifyChange()
                completion(.failure(saveError))
            } else {
                let snap = self.makeSnapshot()
                self.deltaAccumulator.markSynced()
                completion(.success(snap))
            }
        }
    }

    func removeAll(completion: @escaping (Result<DownloadSnapshot, Error>) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            self.media.reset()
            var removeError: Error?
            do {
                try self.store?.removeAll()
            } catch {
                removeError = error
            }
            self.deltaAccumulator.recordFullSync()
            self.scheduleManifestFlushIfNeeded()
            self.cancelUnwanted()
            self.syncLookupIndex()
            self.postFilesChanged(immediate: true)
            if let removeError {
                self.notifyChange()
                completion(.failure(removeError))
            } else {
                let snap = self.makeSnapshot()
                self.deltaAccumulator.markSynced()
                completion(.success(snap))
            }
        }
    }

    /// Removes what is kept for one account. Another account that is open stays open, and its downloads go on.
    func remove(owner: String, completion: @escaping (Result<Void, Error>) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            guard let parent = self.parent else {
                return completion(.failure(CocoaError(.fileNoSuchFile)))
            }
            if self.store?.owner == owner { self.detachOnQueue() }
            completion(Result { try DownloadStore.remove(owner: owner, parent: parent) })
        }
    }

    /// The downloaded file to play instead of streaming `url`, if there is one.
    func localAudio(for url: URL) -> URL? {
        snapshotLock.lock()
        defer { snapshotLock.unlock() }
        return indexedReadyAudioByURL[url.absoluteString]
    }

    func localArt(for url: URL) -> URL? {
        snapshotLock.lock()
        defer { snapshotLock.unlock() }
        return indexedArtByCoverURL[url.absoluteString]
    }

    func hasOfflineContent(forServerOrigin serverURL: URL?) -> Bool {
        snapshotLock.lock()
        let owner = indexedOwner
        let hasReady = indexedHasLibrary || !indexedReadyAudioByURL.isEmpty
        snapshotLock.unlock()
        guard hasReady, let owner else { return false }
        return DownloadStore.owner(owner, matchesServerOrigin: serverURL)
    }

    // MARK: - Snapshots & Notifications

    private func openStore(parent: URL, owner: String) {
        store = DownloadStore(parent: parent, owner: owner)
        scheduleManifestFlushIfNeeded()
        deltaAccumulator.recordFullSync()
        syncLookupIndex()
        postFilesChanged(immediate: true)
        notifyChange()
    }

    private func syncLookupIndex() {
        let index = store?.lookupIndex()
        let hasLibrary = store?.hasOfflineLibrary == true
        snapshotLock.lock()
        indexedHasLibrary = hasLibrary
        indexedOwner = index?.owner
        indexedReadyAudioByURL = index?.readyAudioByURL ?? [:]
        indexedArtByCoverURL = index?.artByCoverURL ?? [:]
        snapshotLock.unlock()
    }

    private func insertReadyAudio(_ file: URL, for url: String) {
        snapshotLock.lock()
        if indexedReadyAudioByURL[url] == nil {
            indexedReadyAudioByURL[url] = file
        }
        snapshotLock.unlock()
    }

    private func insertArt(_ file: URL, for cover: String) {
        snapshotLock.lock()
        indexedArtByCoverURL[cover] = file
        snapshotLock.unlock()
    }

    private func makeSnapshot() -> DownloadSnapshot {
        let version = deltaAccumulator.version
        return store?.snapshot(waitsForWifi: waitsForWifi, version: version, metered: onCellularOnly)
            ?? .empty(version: version)
    }

    @discardableResult
    private func evictIfNeeded() -> Bool {
        guard let store, storageCapBytes > 0, store.readyBytes > storageCapBytes else { return false }
        let evicted = (try? store.evictLRU(
            capBytes: storageCapBytes,
            protectedSongIds: activeBatchSongIds,
            protectedURL: currentlyPlayingURL
        )) ?? []
        guard !evicted.isEmpty else { return false }
        media.prune(store: store)
        deltaAccumulator.recordStructuralChange(
            changedSongIds: [],
            removedSongIds: Set(evicted),
            collectionsChanged: true
        )
        cancelUnwanted()
        syncLookupIndex()
        postFilesChanged(immediate: true)
        return true
    }

    private func notifyChange() {
        onChange?()
    }

    private func postFilesChanged(immediate: Bool = false) {
        if immediate {
            filesChangedCoalescer.triggerImmediately()
        } else {
            filesChangedCoalescer.schedule()
        }
    }

    // MARK: - Coalesced Manifest Persistence

    /// Schedules a coalesced manifest flush on `queue` when the store has unflushed mutations,
    /// or cancels any pending timer if the store already flushed.
    private func scheduleManifestFlushIfNeeded() {
        guard let store, store.isDirty else {
            manifestFlushWorkItem?.cancel()
            manifestFlushWorkItem = nil
            return
        }
        let due = DispatchTime.now() + (store.hasUnsavedFailure ? Self.failureFlushDelay : Self.manifestFlushDelay)
        if manifestFlushWorkItem != nil, manifestFlushDue <= due { return }
        manifestFlushWorkItem?.cancel()
        let workItem = DispatchWorkItem { [weak self] in
            self?.flushManifestIfNeeded()
        }
        manifestFlushWorkItem = workItem
        manifestFlushDue = due
        queue.asyncAfter(deadline: due, execute: workItem)
    }

    /// Cancels any scheduled debounce timer and immediately flushes dirty manifest state on `queue`.
    private func flushManifestIfNeeded() {
        manifestFlushWorkItem?.cancel()
        manifestFlushWorkItem = nil
        do {
            try store?.flushIfNeeded()
        } catch {
            if DownloadStore.isOutOfSpaceError(error), isFull(after: error) { haltQueueForSpace() }
        }
    }

    @objc private func handleAppWillResignActive() {
        queue.async { [weak self] in
            self?.flushManifestIfNeeded()
        }
    }

    @objc private func handleAppDidEnterBackground() {
        if backgroundFlushTask == .invalid {
            backgroundFlushTask = UIApplication.shared.beginBackgroundTask(withName: "flush-downloads-manifest") { [weak self] in
                self?.endBackgroundFlushTask()
            }
        }
        queue.async { [weak self] in
            self?.flushManifestIfNeeded()
            DispatchQueue.main.async {
                self?.endBackgroundFlushTask()
            }
        }
    }

    private func endBackgroundFlushTask() {
        guard backgroundFlushTask != .invalid else { return }
        UIApplication.shared.endBackgroundTask(backgroundFlushTask)
        backgroundFlushTask = .invalid
    }

    @objc private func handleAppWillTerminate() {
        queue.sync {
            self.flushManifestIfNeeded()
        }
    }

    // MARK: - Transfers

    private func wanted() -> Set<DownloadJob> {
        guard let store else { return [] }
        let songs = store.manifest.waiting.map { DownloadJob.song(owner: store.owner, id: $0.id, url: $0.address) }
        return Set(songs + store.missingArt().map { DownloadJob.art(owner: store.owner, cover: $0) })
    }

    private func isStillWanted(_ job: DownloadJob) -> Bool {
        guard let store, job.owner == store.owner else { return false }
        switch job {
        case .song(_, let id, let url):
            guard let song = store.manifest.songs[id] else { return false }
            return song.state == .waiting && song.address == url
        case .art(_, let cover):
            return store.localArt(for: cover) == nil && store.missingArt().contains(cover)
        }
    }

    /// Start transfers for waiting items up to the bounded concurrency window.
    private func resumeOnQueue() {
        let expectedGeneration = generation
        session.getAllTasks { [weak self] tasks in
            self?.queue.async {
                guard let self, self.generation == expectedGeneration else { return }
                self.start(besides: tasks)
            }
        }
    }

    private func start(besides tasks: [URLSessionTask]) {
        removeLeftovers(besides: tasks)
        let wanted = wanted()
        var liveTaskIDs: Set<Int> = []
        for task in tasks where task.state == .running || task.state == .suspended {
            liveTaskIDs.insert(task.taskIdentifier)
            guard let job = DownloadJob(taskDescription: task.taskDescription) else {
                task.cancel()
                continue
            }
            // Another account's transfers stop here too; its songs stay waiting in its own store,
            // and start again when that account is back.
            if !wanted.contains(job) || (active[job].map { $0.taskIdentifier != task.taskIdentifier } ?? false) {
                task.cancel()
            } else {
                active[job] = task
            }
        }
        for (job, task) in active where !wanted.contains(job) || !liveTaskIDs.contains(task.taskIdentifier) {
            active[job] = nil
        }
        scheduler.reconcile(wanted: wanted, active: Set(active.keys))
        guard scheduler.hasPendingToStart || media.hasPendingToStart else { return }
        // Refresh cookies on explicit resume so re-authenticated sessions pick up fresh cookies.
        cachedCookies = nil
        drainPendingOnQueue()
    }

    /// Gives back the room that failed and cancelled transfers still take, once none is running.
    private func removeLeftoversWhenIdle() {
        guard active.isEmpty else { return }
        let expectedGeneration = generation
        session.getAllTasks { [weak self] tasks in
            self?.queue.async {
                guard let self, self.generation == expectedGeneration else { return }
                self.removeLeftovers(besides: tasks)
            }
        }
    }

    private func removeLeftovers(besides tasks: [URLSessionTask]) {
        // `active` too: an answer from before another start does not know that one's transfers.
        guard active.isEmpty, tasks.allSatisfy({ $0.state == .completed }) else { return }
        let nothingWaiting = store?.manifest.waiting.isEmpty ?? false
        if let caches = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask).first {
            DownloadSpace.removeLeftovers(inCaches: caches, nothingWaiting: nothingWaiting)
        }
        if media.isIdle {
            DownloadSpace.removeLeftovers(
                inTemporary: FileManager.default.temporaryDirectory, nothingWaiting: nothingWaiting)
        }
    }

    private static var uptime: TimeInterval { ProcessInfo.processInfo.systemUptime }

    /// Asks for everything still waiting once the server's pause is over.
    private func resumeAfterPause() {
        pauseEnd?.cancel()
        let workItem = DispatchWorkItem { [weak self] in
            self?.pauseEnd = nil
            self?.resumeOnQueue()
        }
        pauseEnd = workItem
        queue.asyncAfter(deadline: .now() + backoff.remaining(at: Self.uptime), execute: workItem)
    }

    /// A clean slate: another account, or the user asked again.
    private func forgetRetries() {
        retries.removeAll()
        backoff = DownloadBackoff()
        pauseEnd?.cancel()
        pauseEnd = nil
    }

    private func drainPendingOnQueue() {
        guard pauseEnd == nil, scheduler.hasPendingToStart || media.hasPendingToStart else { return }
        if let cookies = cachedCookies {
            startPending(cookies: cookies)
        } else if cookieFetchGeneration != generation, let fetch = cookies {
            let fetchGeneration = generation
            cookieFetchGeneration = fetchGeneration
            DispatchQueue.main.async {
                fetch { [weak self] found in
                    self?.queue.async {
                        guard let self, self.generation == fetchGeneration else { return }
                        self.cookieFetchGeneration = nil
                        self.cachedCookies = found
                        self.startPending(cookies: found)
                    }
                }
            }
        }
    }

    private func startPending(cookies: [HTTPCookie]) {
        guard pauseEnd == nil, let store else { return }
        media.startPending(store: store, cookies: cookies)
        while scheduler.hasPendingToStart {
            let batch = scheduler.takeNextBatch()
            guard !batch.isEmpty else { break }
            for job in batch {
                guard job.owner == store.owner, active[job] == nil, let url = URL(string: job.url) else {
                    if active[job] == nil {
                        scheduler.complete(job)
                    }
                    continue
                }
                let request = Self.request(for: url, cookies: cookies)
                let task = session.downloadTask(with: request)
                task.taskDescription = job.taskDescription
                active[job] = task
                task.resume()
            }
        }
    }

    static func request(for url: URL, cookies: [HTTPCookie]) -> URLRequest {
        var request = URLRequest(url: url)
        request.httpShouldHandleCookies = false
        let mine = AudioEngine.cookies(cookies, for: url)
        for (name, value) in HTTPCookie.requestHeaderFields(with: mine) {
            request.setValue(value, forHTTPHeaderField: name)
        }
        return request
    }

    private func cancelUnwanted() {
        if let store { media.prune(store: store) }
        let wanted = wanted()
        for (job, task) in active where !wanted.contains(job) {
            active[job] = nil
            task.cancel()
        }
        scheduler.prune(wanted: wanted)
        removeLeftoversWhenIdle()
    }

    /// The room iOS would make for something the user asked for: what Settings calls available.
    static func freeBytes() -> Int64? {
        guard let folder = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
        else { return nil }
        // The parent, since the folder itself may not exist before the first download.
        let values = try? folder.deletingLastPathComponent().resourceValues(
            forKeys: [.volumeAvailableCapacityForImportantUsageKey, .volumeAvailableCapacityKey])
        if let important = values?.volumeAvailableCapacityForImportantUsage, important > 0 { return important }
        return values?.volumeAvailableCapacity.map { Int64($0) }
    }

    /// Room was made since, or there always was: builds before `DownloadSpace` called any file error
    /// a full phone.
    private func retrySpaceFailuresIfThereIsRoom() {
        guard let store, let free = Self.freeBytes(), free >= DownloadSpace.roomAgain else { return }
        let ids = store.manifest.songs.values.filter { $0.failure == .space }.map(\.id)
        guard !ids.isEmpty else { return }
        _ = try? store.retryFailed(only: .space)
        deltaAccumulator.recordSongsChanged(ids)
    }

    private func isFull(after error: Error) -> Bool {
        DownloadSpace.isFull(after: error, freeBytes: Self.freeBytes())
    }

    /// The phone has room but could not save this song: it stays waiting and `didComplete` starts it
    /// again, until it has had its tries. The rest of the queue goes on.
    private func couldNotSave(_ job: DownloadJob, in store: DownloadStore) {
        guard case .song(_, let id, let url) = job else { return }
        if retries[job, default: 0] < Self.serverRetries {
            retries[job, default: 0] += 1
            return
        }
        try? store.failed(song: id, from: url, because: .device)
        deltaAccumulator.recordSongChanged(id)
        scheduleManifestFlushIfNeeded()
    }

    /// Cancels all active transfers, clears pending work, and marks every remaining waiting song
    /// as failed due to `.space` so no further downloads start until the user retries.
    private func haltQueueForSpace() {
        media.reset()
        for task in active.values {
            task.cancel()
        }
        active.removeAll()
        forgetRetries()
        scheduler.halt()
        let waitingIds = store?.manifest.songs.values
            .filter { $0.state == .waiting }
            .map(\.id) ?? []
        // They failed even when a full phone has no room to write that down.
        _ = try? store?.failAllWaiting(because: .space)
        if !waitingIds.isEmpty { deltaAccumulator.recordSongsChanged(waitingIds) }
        syncLookupIndex()
        notifyChange()
        removeLeftoversWhenIdle()
    }

    // MARK: - URLSessionDownloadDelegate

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask,
                    didFinishDownloadingTo location: URL) {
        // The file is gone when this returns, so it is taken here and now on `delegateQueue` (`queue`).
        guard let store, let job = DownloadJob(taskDescription: downloadTask.taskDescription),
              job.owner == store.owner else { return }
        let response = downloadTask.response as? HTTPURLResponse
        let status = response?.statusCode ?? 0
        let type = response?.mimeType?.lowercased() ?? ""
        do {
            switch job {
            case .song(_, let id, let url):
                // A sign-in page answers 200 as well.
                // 206 is iOS picking up a transfer that broke off; the file is whole all the same.
                switch SongDownloadDisposition.classify(
                    status: status,
                    mimeType: response?.mimeType,
                    attempt: retries[job, default: 0],
                    maxServerRetries: Self.serverRetries
                ) {
                case .accept:
                    try store.take(location, song: id, from: url)
                    if let stream = store.manifest.songs[id]?.url, let file = store.localAudio(for: stream) {
                        insertReadyAudio(file, for: stream)
                    }
                    // A start that did not know this one was done may have asked again.
                    if let other = active[job], other.taskIdentifier != downloadTask.taskIdentifier {
                        other.cancel()
                    }
                    retries[job] = nil
                    backoff.succeeded(job)
                    deltaAccumulator.recordSongChanged(id)
                    _ = evictIfNeeded()
                    scheduleManifestFlushIfNeeded()
                    postFilesChanged()
                case .retry:
                    retries[job, default: 0] += 1 // still waiting: `didComplete` starts it again
                case .busy:
                    let retryAfter = DownloadBackoff.retryAfter(response?.value(forHTTPHeaderField: "Retry-After"))
                    let again = backoff.serverBusy(job, retryAfter: retryAfter, at: Self.uptime)
                    resumeAfterPause() // still waiting, unless it gave up below
                    if !again {
                        try store.failed(song: id, from: url, because: .server)
                        deltaAccumulator.recordSongChanged(id)
                        scheduleManifestFlushIfNeeded()
                    }
                case .fail(let reason):
                    try store.failed(song: id, from: url, because: reason)
                    deltaAccumulator.recordSongChanged(id)
                    scheduleManifestFlushIfNeeded()
                }
            case .art(_, let cover):
                if status == 200 || status == 206, type.hasPrefix("image/") {
                    try store.takeArt(location, cover: cover)
                    if let file = store.localArt(for: cover) {
                        insertArt(file, for: cover)
                    }
                    deltaAccumulator.recordCoverArrived()
                }
            }
        } catch {
            if isFull(after: error) {
                haltQueueForSpace()
            } else if isStillWanted(job) {
                couldNotSave(job, in: store)
            } else if case .song(_, let id, _) = job {
                // The song itself is here; only writing the manifest failed.
                deltaAccumulator.recordSongChanged(id)
                syncLookupIndex()
                postFilesChanged()
                scheduleManifestFlushIfNeeded()
            }
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        // Runs on `delegateQueue` (backed by `queue`).
        guard session === self.session else { return }
        guard let job = DownloadJob(taskDescription: task.taskDescription) else { return }
        // Cancelled and asked for again: the newer transfer speaks for it.
        if let current = active[job], current.taskIdentifier != task.taskIdentifier { return }
        active[job] = nil
        scheduler.complete(job)
        guard let store, job.owner == store.owner else { return }
        let code = (error as? URLError)?.code
        let unsaved = error.map(DownloadSpace.isSaveError) ?? false
        // Cancelled is the user's doing, or iOS's for an app that was swiped away: it stays
        // waiting, and the next `open` starts it again.
        if let error, code != .cancelled {
            if unsaved {
                if isFull(after: error) {
                    haltQueueForSpace()
                    return
                }
                couldNotSave(job, in: store)
            } else if case .song(_, let id, let url) = job {
                try? store.failed(song: id, from: url, because: .network)
                deltaAccumulator.recordSongChanged(id)
                scheduleManifestFlushIfNeeded()
            }
        }
        if error == nil || unsaved, let tries = retries[job], isStillWanted(job),
                  (task.response as? HTTPURLResponse)?.statusCode != 401 {
            let retryGeneration = generation
            queue.asyncAfter(deadline: .now() + Double(tries) * 5) { [weak self] in
                guard let self, self.generation == retryGeneration, self.retries[job] == tries else { return }
                self.resumeOnQueue()
            }
        }
        drainPendingOnQueue()
        if active.isEmpty {
            if store.manifest.waiting.isEmpty {
                activeBatchSongIds.removeAll()
            }
            flushManifestIfNeeded()
            removeLeftoversWhenIdle()
        }
        notifyChange()
    }
}
