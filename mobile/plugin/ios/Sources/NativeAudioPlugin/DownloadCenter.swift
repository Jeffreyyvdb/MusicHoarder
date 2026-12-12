import Foundation
import Network
import OfflineMusic

/// Fetches what the active account's `DownloadStore` is waiting for, and answers the player's
/// question whether a track is on the device.
///
/// The transfers belong to a background `URLSession`: iOS carries them on with the phone locked or
/// the app suspended, and hands over what finished when the app next runs. One session with one
/// identifier per process, so this is shared, while the plugin that drives it is built again with
/// each web view. Main thread only, the session's delegate calls included.
final class DownloadCenter: NSObject, URLSessionDownloadDelegate {
    static let shared = DownloadCenter()
    /// Songs arrived on the device, or left it. Posted on the main thread.
    static let filesChanged = Notification.Name("MusicHoarderDownloadedFilesChanged")

    private static let sessionIdentifier = "com.musichoarder.downloads"
    private static let ownerKey = "MusicHoarderDownloadsOwner"
    /// An error of the server's own (a restart, a slow disk) is tried again this often per song.
    private static let serverRetries = 2

    /// The store of the account that last opened it. Kept between starts, since the offline page
    /// runs when nobody can be asked who is signed in.
    private(set) var store: DownloadStore?
    var onChange: (() -> Void)?
    /// The web view's cookies that belong to a URL: the session cookie authorises a stream.
    var cookies: ((@escaping ([HTTPCookie]) -> Void) -> Void)?

    private let parent = DownloadStore.parentForThisApp()
    private lazy var session: URLSession = {
        let config = URLSessionConfiguration.background(withIdentifier: Self.sessionIdentifier)
        // Albums are lossless files, often hundreds of megabytes: never from a data plan.
        config.allowsCellularAccess = false
        config.httpMaximumConnectionsPerHost = 3
        config.httpShouldSetCookies = false
        config.httpCookieAcceptPolicy = .never
        config.sessionSendsLaunchEvents = false
        return URLSession(configuration: config, delegate: self, delegateQueue: .main)
    }()
    /// The transfer each job is waiting for. An answer from any other one is an old one's.
    private var active: [Job: URLSessionTask] = [:]
    private var retries: [Job: Int] = [:]
    private let network = NWPathMonitor()
    /// Only mobile data is there to fetch with, and that is never used.
    private(set) var waitsForWifi = false

    private enum Job: Hashable, Codable {
        case song(owner: String, id: Int, url: String)
        case art(owner: String, cover: String)

        var url: String {
            switch self {
            case .song(_, _, let url): return url
            case .art(_, let cover): return cover
            }
        }

        var owner: String {
            switch self {
            case .song(let owner, _, _), .art(let owner, _): return owner
            }
        }

        /// The session keeps a task's description across restarts of the app, and nothing else
        /// that would say what the task was for.
        var description: String? {
            (try? JSONEncoder().encode(self)).map { String(decoding: $0, as: UTF8.self) }
        }

        init?(_ task: URLSessionTask) {
            guard let text = task.taskDescription,
                  let job = try? JSONDecoder().decode(Job.self, from: Data(text.utf8))
            else { return nil }
            self = job
        }
    }

    override private init() {
        super.init()
        if let owner = UserDefaults.standard.string(forKey: Self.ownerKey), let parent {
            store = DownloadStore(parent: parent, owner: owner)
        }
        network.pathUpdateHandler = { [weak self] path in
            guard let self else { return }
            let waits = path.status == .satisfied && path.usesInterfaceType(.cellular)
                && !path.usesInterfaceType(.wifi)
            guard waits != self.waitsForWifi else { return }
            self.waitsForWifi = waits
            self.onChange?()
        }
        network.start(queue: .main)
    }

    /// Take over the transfers of an earlier start, and what they finished since. Starts none: until
    /// a page has loaded, the web view may not have its cookies yet, and `open` follows that.
    func wake() { _ = session }

    // MARK: - What the page asks for

    /// This account is the one signed in. Picks up whatever an earlier start left unfinished.
    func open(owner: String) {
        if store?.owner != owner, let parent {
            store = DownloadStore(parent: parent, owner: owner)
            UserDefaults.standard.set(owner, forKey: Self.ownerKey)
        }
        if (store?.retryFailed(only: .auth) ?? 0) > 0 {
            onChange?()
        }
        resume()
    }

    func keep(_ collection: DownloadCollection, songs: [DownloadSong], appending: Bool) {
        retries = [:] // asked for again, by hand
        store?.keep(collection, songs: songs, appending: appending)
        resume()
        onChange?()
    }

    func retryFailed() {
        retries = [:]
        store?.retryFailed()
        resume()
        onChange?()
    }

    func remove(collection id: String) {
        store?.remove(collection: id)
        cancelUnwanted()
        NotificationCenter.default.post(name: Self.filesChanged, object: nil)
        onChange?()
    }

    func remove(song id: Int) {
        store?.remove(song: id)
        cancelUnwanted()
        NotificationCenter.default.post(name: Self.filesChanged, object: nil)
        onChange?()
    }

    func removeAll() {
        store?.removeAll()
        cancelUnwanted()
        NotificationCenter.default.post(name: Self.filesChanged, object: nil)
        onChange?()
    }

    /// The downloaded file to play instead of streaming `url`, if there is one.
    func localAudio(for url: URL) -> URL? { store?.localAudio(for: url.absoluteString) }
    func localArt(for url: URL) -> URL? { store?.localArt(for: url.absoluteString) }

    // MARK: - Transfers

    private func wanted() -> Set<Job> {
        guard let store else { return [] }
        let songs = store.manifest.waiting.map { Job.song(owner: store.owner, id: $0.id, url: $0.url) }
        return Set(songs + store.missingArt().map { Job.art(owner: store.owner, cover: $0) })
    }

    /// Start a transfer for everything that is waited for and has none. Safe to call at any time:
    /// the session is asked what it already carries.
    func resume() {
        session.getAllTasks { [weak self] tasks in
            DispatchQueue.main.async { self?.start(besides: tasks) }
        }
    }

    private func start(besides tasks: [URLSessionTask]) {
        let wanted = wanted()
        for task in tasks where task.state == .running || task.state == .suspended {
            guard let job = Job(task) else { task.cancel(); continue }
            // Another account's transfers stop here too; its songs stay waiting in its own store,
            // and start again when that account is back.
            if !wanted.contains(job) || (active[job].map { $0.taskIdentifier != task.taskIdentifier } ?? false) {
                task.cancel()
            } else {
                active[job] = task
            }
        }
        let missing = wanted.filter { active[$0] == nil }
        guard !missing.isEmpty else { return }
        cookies? { [weak self] cookies in
            DispatchQueue.main.async { self?.start(missing, cookies: cookies) }
        }
    }

    private func start(_ jobs: Set<Job>, cookies: [HTTPCookie]) {
        let wanted = wanted()
        // Covers first: they are small, and the list is bare without them.
        let ordered = jobs.sorted { left, _ in if case .art = left { return true } else { return false } }
        for job in ordered where wanted.contains(job) && active[job] == nil {
            guard let url = URL(string: job.url) else { continue }
            var request = URLRequest(url: url)
            request.httpShouldHandleCookies = false
            let mine = AudioEngine.cookies(cookies, for: url)
            for (name, value) in HTTPCookie.requestHeaderFields(with: mine) {
                request.setValue(value, forHTTPHeaderField: name)
            }
            let task = session.downloadTask(with: request)
            task.taskDescription = job.description
            active[job] = task
            task.resume()
        }
    }

    private func cancelUnwanted() {
        let wanted = wanted()
        for (job, task) in active where !wanted.contains(job) {
            active[job] = nil
            task.cancel()
        }
    }

    // MARK: - URLSessionDownloadDelegate

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask,
                    didFinishDownloadingTo location: URL) {
        // The file is gone when this returns, so it is taken here and now.
        guard let store, let job = Job(downloadTask), job.owner == store.owner else { return }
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
                    NotificationCenter.default.post(name: Self.filesChanged, object: nil)
                } else if (status >= 500 || status == 429), retries[job, default: 0] < Self.serverRetries {
                    retries[job, default: 0] += 1 // still waiting: `didComplete` starts it again
                } else if status == 401 {
                    store.failed(song: id, from: url, because: .auth)
                } else {
                    store.failed(song: id, from: url, because: status == 403 || status == 404 ? .gone : .server)
                }
            case .art(_, let cover):
                if status == 200 || status == 206, type.hasPrefix("image/") { try store.takeArt(location, cover: cover) }
            }
        } catch {
            if case .song(_, let id, let url) = job { store.failed(song: id, from: url, because: .space) }
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        guard let job = Job(task) else { return }
        // Cancelled and asked for again: the newer transfer speaks for it.
        if let current = active[job], current.taskIdentifier != task.taskIdentifier { return }
        active[job] = nil
        guard let store, job.owner == store.owner else { return }
        let code = (error as? URLError)?.code
        // Cancelled is the user's doing, or iOS's for an app that was swiped away: it stays
        // waiting, and the next `open` starts it again.
        if case .song(_, let id, let url) = job, let error, code != .cancelled {
            let full = code == .cannotWriteToFile || code == .cannotCreateFile
                || (error as NSError).domain == NSPOSIXErrorDomain && (error as NSError).code == Int(ENOSPC)
            store.failed(song: id, from: url, because: full ? .space : .network)
        } else if error == nil, let tries = retries[job], wanted().contains(job),
                  (task.response as? HTTPURLResponse)?.statusCode != 401 {
            DispatchQueue.main.asyncAfter(deadline: .now() + Double(tries) * 5) { [weak self] in
                self?.resume()
            }
        }
        onChange?()
    }
}
