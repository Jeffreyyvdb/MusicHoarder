import Foundation
import Network
import OfflineMusic

/// Fetches what the active account's `DownloadStore` is waiting for, and answers the player's
/// question whether a track is on the device.
///
/// The transfers belong to a background `URLSession`: iOS carries them on with the phone locked or
/// the app suspended, and hands over what finished when the app next runs. One session with one
/// identifier per process, so this is shared, while the plugin that drives it is built again with
/// each web view. All store I/O and session delegate callbacks run on a dedicated serial
/// background queue; main-thread readers (`AudioEngine`, `DownloadsPlugin`) read an immutable
/// published `DownloadSnapshot` in O(1) without touching disk.
final class DownloadCenter: NSObject, URLSessionDownloadDelegate {
    static let shared = DownloadCenter()
    /// Songs arrived on the device, or left it. Posted on the main thread.
    static let filesChanged = Notification.Name("MusicHoarderDownloadedFilesChanged")

    private static let sessionIdentifier = "com.musichoarder.downloads"
    private static let ownerKey = "MusicHoarderDownloadsOwner"
    /// An error of the server's own (a restart, a slow disk) is tried again this often per song.
    private static let serverRetries = 2

    /// Serial background queue isolating all `DownloadStore` disk I/O and transfer bookkeeping.
    private let queue = DispatchQueue(label: "com.musichoarder.downloads.io", qos: .utility)
    private lazy var delegateQueue: OperationQueue = {
        let opQueue = OperationQueue()
        opQueue.name = "com.musichoarder.downloads.session"
        opQueue.maxConcurrentOperationCount = 1
        opQueue.underlyingQueue = queue
        return opQueue
    }()

    /// Lock protecting only the published immutable snapshot for O(1) main-thread reads.
    private let snapshotLock = NSLock()
    private var _snapshot: DownloadSnapshot = .empty

    /// Immutable snapshot of the active store, safe to read synchronously from any thread.
    var snapshot: DownloadSnapshot {
        snapshotLock.lock()
        defer { snapshotLock.unlock() }
        return _snapshot
    }

    // All mutable state below is accessed exclusively on `queue`.
    private var store: DownloadStore?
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

    private lazy var session: URLSession = {
        let config = URLSessionConfiguration.background(withIdentifier: Self.sessionIdentifier)
        // Albums are lossless files, often hundreds of megabytes: never from a data plan.
        config.allowsCellularAccess = false
        config.httpMaximumConnectionsPerHost = 3
        config.httpShouldSetCookies = false
        config.httpCookieAcceptPolicy = .never
        config.sessionSendsLaunchEvents = false
        return URLSession(configuration: config, delegate: self, delegateQueue: delegateQueue)
    }()

    /// The transfer each job is waiting for. An answer from any other one is an old one's.
    private var active: [DownloadJob: URLSessionTask] = [:]
    /// Bounded to `defaultMaxConcurrent` (6) so the session pipeline stays full without submitting
    /// every waiting song at once. Because `sessionSendsLaunchEvents` is false, batches beyond the
    /// active window start when the user returns to the app.
    private var scheduler = DownloadScheduler(maxConcurrent: DownloadScheduler.defaultMaxConcurrent)
    private var retries: [DownloadJob: Int] = [:]
    private let network = NWPathMonitor()
    /// Only mobile data is there to fetch with, and that is never used.
    private var waitsForWifi = false

    override private init() {
        super.init()
        serverObserver = NotificationCenter.default.addObserver(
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
                self.store = DownloadStore(parent: parent, owner: owner)
                self.publishSnapshot()
                self.postFilesChanged()
                self.notifyChange()
            }
        }
        network.pathUpdateHandler = { [weak self] path in
            guard let self else { return }
            let waits = path.status == .satisfied && path.usesInterfaceType(.cellular)
                && !path.usesInterfaceType(.wifi)
            guard waits != self.waitsForWifi else { return }
            self.waitsForWifi = waits
            self.publishSnapshot()
            self.notifyChange()
        }
        network.start(queue: queue)
    }

    deinit {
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
            if self.parent == nil {
                self.parent = DownloadStore.parentForThisApp()
            }
            if let store = self.store {
                if !DownloadStore.owner(store.owner, matchesServerOrigin: serverURL) {
                    self.detachOnQueue()
                }
                return
            }
            guard let owner = UserDefaults.standard.string(forKey: Self.ownerKey) else { return }
            if DownloadStore.owner(owner, matchesServerOrigin: serverURL), let parent = self.parent {
                self.store = DownloadStore(parent: parent, owner: owner)
                self.publishSnapshot()
                self.postFilesChanged()
                self.notifyChange()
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
        generation &+= 1
        let detachedGeneration = generation
        for task in active.values { task.cancel() }
        active.removeAll()
        retries.removeAll()
        cachedCookies = nil
        scheduler.halt()
        store = nil
        UserDefaults.standard.removeObject(forKey: Self.ownerKey)
        publishSnapshot()
        postFilesChanged()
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
    func open(owner: String, completion: @escaping (DownloadSnapshot) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            if self.parent == nil {
                self.parent = DownloadStore.parentForThisApp()
            }
            if self.store?.owner != owner, let parent = self.parent {
                self.generation &+= 1
                for task in self.active.values { task.cancel() }
                self.active.removeAll()
                self.retries.removeAll()
                self.cachedCookies = nil
                self.scheduler.halt()
                self.store = DownloadStore(parent: parent, owner: owner)
                UserDefaults.standard.set(owner, forKey: Self.ownerKey)
                self.postFilesChanged()
            }
            // Signed in again: what stopped at the sign-in page can go on.
            if ((try? self.store?.retryFailed(only: .auth)) ?? 0) > 0 { self.notifyChange() }
            let snap = self.publishSnapshot()
            self.resumeOnQueue()
            DispatchQueue.main.async { completion(snap) }
        }
    }

    /// What is on the device. Asked on `queue`, so a page that loads before the store has been read
    /// from disk gets the answer after it, not an empty library.
    func library(completion: @escaping (DownloadSnapshot) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            let snap = self.snapshot
            DispatchQueue.main.async { completion(snap) }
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
            self.retries = [:] // asked for again, by hand
            do {
                try self.store?.keep(collection, songs: songs, appending: appending)
            } catch {
                self.publishSnapshot()
                self.notifyChange()
                DispatchQueue.main.async { completion(.failure(error)) }
                return
            }
            let snap = self.publishSnapshot()
            self.resumeOnQueue()
            self.notifyChange()
            DispatchQueue.main.async { completion(.success(snap)) }
        }
    }

    func retryFailed(completion: @escaping (Result<DownloadSnapshot, Error>) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            self.retries = [:]
            do {
                try self.store?.retryFailed()
            } catch {
                self.publishSnapshot()
                self.notifyChange()
                DispatchQueue.main.async { completion(.failure(error)) }
                return
            }
            let snap = self.publishSnapshot()
            self.resumeOnQueue()
            self.notifyChange()
            DispatchQueue.main.async { completion(.success(snap)) }
        }
    }

    func remove(collection id: String, completion: @escaping (Result<DownloadSnapshot, Error>) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            var saveError: Error?
            do {
                try self.store?.remove(collection: id)
            } catch {
                saveError = error
            }
            self.cancelUnwanted()
            let snap = self.publishSnapshot()
            self.postFilesChanged()
            self.notifyChange()
            if let saveError {
                DispatchQueue.main.async { completion(.failure(saveError)) }
            } else {
                DispatchQueue.main.async { completion(.success(snap)) }
            }
        }
    }

    func remove(song id: Int, completion: @escaping (Result<DownloadSnapshot, Error>) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            var saveError: Error?
            do {
                try self.store?.remove(song: id)
            } catch {
                saveError = error
            }
            self.cancelUnwanted()
            let snap = self.publishSnapshot()
            self.postFilesChanged()
            self.notifyChange()
            if let saveError {
                DispatchQueue.main.async { completion(.failure(saveError)) }
            } else {
                DispatchQueue.main.async { completion(.success(snap)) }
            }
        }
    }

    func removeAll(completion: @escaping (Result<DownloadSnapshot, Error>) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            var removeError: Error?
            do {
                try self.store?.removeAll()
            } catch {
                removeError = error
            }
            self.cancelUnwanted()
            let snap = self.publishSnapshot()
            self.postFilesChanged()
            self.notifyChange()
            if let removeError {
                DispatchQueue.main.async { completion(.failure(removeError)) }
            } else {
                DispatchQueue.main.async { completion(.success(snap)) }
            }
        }
    }

    /// The downloaded file to play instead of streaming `url`, if there is one.
    func localAudio(for url: URL) -> URL? { snapshot.readyAudioByURL[url.absoluteString] }
    func localArt(for url: URL) -> URL? { snapshot.artByCoverURL[url.absoluteString] }

    // MARK: - Snapshots & Notifications

    @discardableResult
    private func publishSnapshot() -> DownloadSnapshot {
        let next = store?.snapshot(waitsForWifi: waitsForWifi) ?? .empty
        snapshotLock.lock()
        _snapshot = next
        snapshotLock.unlock()
        return next
    }

    private func notifyChange() {
        guard let onChange else { return }
        DispatchQueue.main.async { onChange() }
    }

    private func postFilesChanged() {
        DispatchQueue.main.async {
            NotificationCenter.default.post(name: Self.filesChanged, object: nil)
        }
    }

    // MARK: - Transfers

    private func wanted() -> Set<DownloadJob> {
        guard let store else { return [] }
        let songs = store.manifest.waiting.map { DownloadJob.song(owner: store.owner, id: $0.id, url: $0.url) }
        return Set(songs + store.missingArt().map { DownloadJob.art(owner: store.owner, cover: $0) })
    }

    private func isStillWanted(_ job: DownloadJob) -> Bool {
        guard let store, job.owner == store.owner else { return false }
        switch job {
        case .song(_, let id, let url):
            guard let song = store.manifest.songs[id] else { return false }
            return song.state == .waiting && song.url == url
        case .art(_, let cover):
            return store.localArt(for: cover) == nil && store.missingArt().contains(cover)
        }
    }

    /// Start transfers for waiting items up to the bounded concurrency window.
    func resume() {
        queue.async { [weak self] in
            self?.resumeOnQueue()
        }
    }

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
        guard scheduler.hasPendingToStart else { return }
        // Refresh cookies on explicit resume so re-authenticated sessions pick up fresh cookies.
        cachedCookies = nil
        drainPendingOnQueue()
    }

    private func drainPendingOnQueue() {
        guard scheduler.hasPendingToStart else { return }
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
        guard let currentOwner = store?.owner else { return }
        while scheduler.hasPendingToStart {
            let batch = scheduler.takeNextBatch()
            guard !batch.isEmpty else { break }
            for job in batch {
                guard job.owner == currentOwner, active[job] == nil, let url = URL(string: job.url) else {
                    if active[job] == nil {
                        scheduler.complete(job)
                    }
                    continue
                }
                var request = URLRequest(url: url)
                request.httpShouldHandleCookies = false
                let mine = AudioEngine.cookies(cookies, for: url)
                for (name, value) in HTTPCookie.requestHeaderFields(with: mine) {
                    request.setValue(value, forHTTPHeaderField: name)
                }
                let task = session.downloadTask(with: request)
                task.taskDescription = job.taskDescription
                active[job] = task
                task.resume()
            }
        }
    }

    private func cancelUnwanted() {
        let wanted = wanted()
        for (job, task) in active where !wanted.contains(job) {
            active[job] = nil
            task.cancel()
        }
        scheduler.prune(wanted: wanted)
    }

    /// Cancels all active transfers, clears pending work, and marks every remaining waiting song
    /// as failed due to `.space` so no further downloads start until the user retries.
    private func haltQueueForSpace() {
        for task in active.values {
            task.cancel()
        }
        active.removeAll()
        retries.removeAll()
        scheduler.halt()
        _ = try? store?.failAllWaiting(because: .space)
        publishSnapshot()
        notifyChange()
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
                if status == 200 || status == 206,
                   type.hasPrefix("audio/") || type == "application/octet-stream" {
                    try store.take(location, song: id, from: url)
                    // A start that did not know this one was done may have asked again.
                    if let other = active[job], other.taskIdentifier != downloadTask.taskIdentifier {
                        other.cancel()
                    }
                    retries[job] = nil
                    publishSnapshot()
                    postFilesChanged()
                } else if (status >= 500 || status == 429), retries[job, default: 0] < Self.serverRetries {
                    retries[job, default: 0] += 1 // still waiting: `didComplete` starts it again
                } else if status == 401 {
                    try store.failed(song: id, from: url, because: .auth)
                    publishSnapshot()
                } else {
                    try store.failed(song: id, from: url, because: status == 403 || status == 404 ? .gone : .server)
                    publishSnapshot()
                }
            case .art(_, let cover):
                if status == 200 || status == 206, type.hasPrefix("image/") {
                    try store.takeArt(location, cover: cover)
                    publishSnapshot()
                }
            }
        } catch {
            if DownloadStore.isOutOfSpaceError(error) {
                haltQueueForSpace()
            } else if case .song(_, let id, let url) = job {
                try? store.failed(song: id, from: url, because: .network)
                publishSnapshot()
            }
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        // Runs on `delegateQueue` (backed by `queue`).
        guard let job = DownloadJob(taskDescription: task.taskDescription) else { return }
        // Cancelled and asked for again: the newer transfer speaks for it.
        if let current = active[job], current.taskIdentifier != task.taskIdentifier { return }
        active[job] = nil
        scheduler.complete(job)
        guard let store, job.owner == store.owner else { return }
        let code = (error as? URLError)?.code
        // Cancelled is the user's doing, or iOS's for an app that was swiped away: it stays
        // waiting, and the next `open` starts it again.
        if let error, code != .cancelled {
            let full = code == .cannotWriteToFile || code == .cannotCreateFile
                || DownloadStore.isOutOfSpaceError(error)
            if full {
                haltQueueForSpace()
                return
            }
            if case .song(_, let id, let url) = job {
                try? store.failed(song: id, from: url, because: .network)
                publishSnapshot()
            }
        } else if error == nil, let tries = retries[job], isStillWanted(job),
                  (task.response as? HTTPURLResponse)?.statusCode != 401 {
            let retryGeneration = generation
            queue.asyncAfter(deadline: .now() + Double(tries) * 5) { [weak self] in
                guard let self, self.generation == retryGeneration, self.retries[job] == tries else { return }
                self.resumeOnQueue()
            }
        }
        drainPendingOnQueue()
        notifyChange()
    }
}
