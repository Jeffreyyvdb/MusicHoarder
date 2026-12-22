import Foundation
import OfflineMusic

/// Runs on DownloadCenter's serial queue. Optional transfers use their own small window so a
/// movie cannot hold up an audio download. The next sync resumes from files already on disk.
final class OfflineMediaSync {
    private static let limit = 2
    private let session: URLSession
    private let refill: () -> Void
    private var pending: [OfflineMediaJob] = []
    private var active: [OfflineMediaJob: (token: UUID, task: URLSessionDownloadTask)] = [:]
    private var retryAfter: [OfflineMediaJob: Date] = [:]
    private var wifi = false

    init(delegateQueue: OperationQueue, refill: @escaping () -> Void) {
        self.refill = refill
        let config = URLSessionConfiguration.ephemeral
        config.allowsCellularAccess = false
        config.httpMaximumConnectionsPerHost = Self.limit
        config.httpShouldSetCookies = false
        config.httpCookieAcceptPolicy = .never
        config.urlCache = nil
        session = URLSession(configuration: config, delegate: nil, delegateQueue: delegateQueue)
    }

    var hasPendingToStart: Bool { wifi && !pending.isEmpty && active.count < Self.limit }

    func setWifi(_ available: Bool) {
        wifi = available
        if !available {
            pending.append(contentsOf: active.keys)
            for transfer in active.values { transfer.task.cancel() }
            active.removeAll()
        }
    }

    func reset() {
        for transfer in active.values { transfer.task.cancel() }
        active.removeAll()
        pending.removeAll()
        retryAfter.removeAll()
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
                // A missing video is normal. Avoid probing it again for every song that lands.
                self.retryAfter[job] = Date().addingTimeInterval(status == 404 ? 3600 : 60)
            }
            active[job] = (token, task)
            task.resume()
        }
    }
}
