import Foundation
import OfflineMusic

/// Runs on DownloadCenter's serial queue. Optional transfers use their own small window so a
/// movie cannot hold up an audio download. The next sync resumes from files already on disk.
final class OfflineMediaSync {
    private static let limit = 2
    private var session: URLSession
    private let queue: DispatchQueue
    private let delegateQueue: OperationQueue
    private let refill: () -> Void
    private var pending: [OfflineMediaJob] = []
    private var active: [OfflineMediaJob: (token: UUID, task: URLSessionDownloadTask)] = [:]
    private var retryAfter: [OfflineMediaJob: Date] = [:]
    private var wifi = false
    private var cellular = false
    private var allowsCellular = false
    /// Separate from the songs' back-off, so a struggling video endpoint never holds up audio.
    private var backoff = DownloadBackoff()
    private var pauseEnd: DispatchWorkItem?

    init(
        queue: DispatchQueue,
        delegateQueue: OperationQueue,
        allowsCellular: Bool = false,
        refill: @escaping () -> Void
    ) {
        self.queue = queue
        self.delegateQueue = delegateQueue
        self.allowsCellular = allowsCellular
        self.refill = refill
        session = Self.makeSession(allowsCellular: allowsCellular, delegateQueue: delegateQueue)
    }

    private static func makeSession(allowsCellular: Bool, delegateQueue: OperationQueue) -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.allowsCellularAccess = allowsCellular
        config.httpMaximumConnectionsPerHost = Self.limit
        config.httpShouldSetCookies = false
        config.httpCookieAcceptPolicy = .never
        config.urlCache = nil
        return URLSession(configuration: config, delegate: nil, delegateQueue: delegateQueue)
    }

    /// No transfer of its own is writing to the app's temporary folder.
    var isIdle: Bool { active.isEmpty }

    private var networkAllowed: Bool {
        wifi || (allowsCellular && cellular)
    }

    var hasPendingToStart: Bool {
        networkAllowed && pauseEnd == nil && !pending.isEmpty && active.count < Self.limit
    }

    func setNetwork(wifi: Bool, cellular: Bool) {
        self.wifi = wifi
        self.cellular = cellular
        if !networkAllowed {
            cancelActiveAndRequeue()
        }
    }

    func setAllowsCellular(_ allowed: Bool) {
        guard allowed != allowsCellular else { return }
        allowsCellular = allowed
        cancelActiveAndRequeue()
        let oldSession = session
        session = Self.makeSession(allowsCellular: allowed, delegateQueue: delegateQueue)
        oldSession.finishTasksAndInvalidate()
        if hasPendingToStart { refill() }
    }

    private func cancelActiveAndRequeue() {
        pending.append(contentsOf: active.keys)
        for transfer in active.values { transfer.task.cancel() }
        active.removeAll()
    }

    func reset() {
        for transfer in active.values { transfer.task.cancel() }
        active.removeAll()
        pending.removeAll()
        retryAfter.removeAll()
        backoff = DownloadBackoff()
        pauseEnd?.cancel()
        pauseEnd = nil
    }

    private static var uptime: TimeInterval { ProcessInfo.processInfo.systemUptime }

    private func resumeAfterPause() {
        pauseEnd?.cancel()
        let workItem = DispatchWorkItem { [weak self] in
            self?.pauseEnd = nil
            self?.refill()
        }
        pauseEnd = workItem
        queue.asyncAfter(deadline: .now() + backoff.remaining(at: Self.uptime), execute: workItem)
    }

    func prune(store: DownloadStore) {
        for (job, transfer) in active where store.manifest.songs[job.id]?.state != .ready {
            active[job] = nil
            transfer.task.cancel()
        }
        pending.removeAll { store.manifest.songs[$0.id]?.state != .ready }
        retryAfter = retryAfter.filter { store.manifest.songs[$0.key.id]?.state == .ready }
        if hasPendingToStart { refill() }
    }

    func reconcile(store: DownloadStore, lyrics: Bool, videos: Bool) throws {
        let missing: [OfflineMediaJob]
        do {
            missing = try store.syncOfflineMedia(lyrics: lyrics, videos: videos)
        } catch {
            reset()
            throw error
        }
        let wanted = Set(missing)
        for (job, transfer) in active where !wanted.contains(job) {
            active[job] = nil
            transfer.task.cancel()
        }
        let now = Date()
        retryAfter = retryAfter.filter { wanted.contains($0.key) && $0.value > now }
        pending = missing.filter { active[$0] == nil && retryAfter[$0] == nil }
    }

    func startPending(store: DownloadStore, cookies: [HTTPCookie]) {
        while hasPendingToStart, let job = pending.popLast() {
            guard store.manifest.songs[job.id]?.state == .ready,
                  let url = job.url(for: store.owner) else { continue }
            let request = DownloadCenter.request(for: url, cookies: cookies)
            let transfer = DownloadJob.song(owner: store.owner, id: job.id, url: url.absoluteString)
            let token = UUID()
            let task = session.downloadTask(with: request) { [weak self, weak store] file, response, error in
                // The completion runs on delegateQueue. A cancelled request can still deliver a
                // file after the account, preferences, or even a re-added song changed.
                guard let self, let store, self.active[job]?.token == token else { return }
                self.active[job] = nil
                defer { self.refill() }
                let status = (response as? HTTPURLResponse)?.statusCode
                do {
                    if error == nil, status == 200, response?.url == url, let file,
                       try store.takeMedia(file, job: job, mimeType: response?.mimeType) {
                        self.backoff.succeeded(transfer)
                        if job.kind == .video {
                            self.pending.append(OfflineMediaJob(id: job.id, kind: .stream))
                        }
                        return
                    }
                } catch {
                    if DownloadStore.isOutOfSpaceError(error) {
                        self.reset()
                        return
                    }
                }
                if error == nil, let status, [429, 502, 503, 504].contains(status) {
                    let header = (response as? HTTPURLResponse)?.value(forHTTPHeaderField: "Retry-After")
                    let again = self.backoff.serverBusy(
                        transfer, retryAfter: DownloadBackoff.retryAfter(header), at: Self.uptime)
                    self.resumeAfterPause()
                    if again {
                        self.pending.append(job)
                        return
                    }
                }
                // A missing video is normal. Avoid probing it again for every song that lands.
                self.retryAfter[job] = Date().addingTimeInterval(status == 404 ? 3600 : 60)
            }
            active[job] = (token, task)
            task.resume()
        }
    }
}
