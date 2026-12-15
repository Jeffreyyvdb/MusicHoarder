import Foundation

/// A single transfer unit tracked across background `URLSession` restarts.
public enum DownloadJob: Hashable, Codable, Sendable {
    case song(owner: String, id: Int, url: String)
    case art(owner: String, cover: String)

    public var url: String {
        switch self {
        case .song(_, _, let url): return url
        case .art(_, let cover): return cover
        }
    }

    public var owner: String {
        switch self {
        case .song(let owner, _, _), .art(let owner, _): return owner
        }
    }

    /// The session keeps a task's description across restarts of the app, and nothing else
    /// that would say what the task was for.
    public var taskDescription: String? {
        (try? JSONEncoder().encode(self)).map { String(decoding: $0, as: UTF8.self) }
    }

    public init?(taskDescription: String?) {
        guard let text = taskDescription,
              let job = try? JSONDecoder().decode(DownloadJob.self, from: Data(text.utf8))
        else { return nil }
        self = job
    }

    /// Strict weak ordering: artwork jobs strictly precede song jobs, with deterministic
    /// tie-breaking within each kind.
    public static func isOrderedBefore(_ lhs: DownloadJob, _ rhs: DownloadJob) -> Bool {
        switch (lhs, rhs) {
        case (.art(let lOwner, let lCover), .art(let rOwner, let rCover)):
            if lOwner != rOwner { return lOwner < rOwner }
            return lCover < rCover
        case (.art, .song):
            return true
        case (.song, .art):
            return false
        case (.song(let lOwner, let lId, let lUrl), .song(let rOwner, let rId, let rUrl)):
            if lOwner != rOwner { return lOwner < rOwner }
            if lId != rId { return lId < rId }
            return lUrl < rUrl
        }
    }
}

/// Bounds how many transfer jobs are active concurrently and refills open slots in priority order.
public struct DownloadScheduler: Sendable {
    /// Above `httpMaximumConnectionsPerHost = 3` so the session pipeline stays full without
    /// submitting hundreds of tasks at once.
    public static let defaultMaxConcurrent = 6

    public let maxConcurrent: Int
    public private(set) var active: Set<DownloadJob> = []
    public private(set) var pending: [DownloadJob] = []

    public init(maxConcurrent: Int = defaultMaxConcurrent) {
        self.maxConcurrent = max(1, maxConcurrent)
    }

    public var availableSlots: Int {
        max(0, maxConcurrent - active.count)
    }

    public var hasPendingToStart: Bool {
        availableSlots > 0 && !pending.isEmpty
    }

    /// Replaces tracked active and pending jobs from the latest wanted set and live tasks.
    public mutating func reconcile(wanted: Set<DownloadJob>, active live: Set<DownloadJob>) {
        active = live
        pending = wanted
            .filter { !live.contains($0) }
            .sorted(by: DownloadJob.isOrderedBefore)
    }

    /// Drops any active or pending jobs that are no longer wanted.
    public mutating func prune(wanted: Set<DownloadJob>) {
        active = active.intersection(wanted)
        pending.removeAll { !wanted.contains($0) }
    }

    /// Marks a job finished (or unstartable), freeing its active slot.
    public mutating func complete(_ job: DownloadJob) {
        active.remove(job)
        pending.removeAll { $0 == job }
    }

    /// Clears all pending jobs (for example, when switching accounts).
    public mutating func clearPending() {
        pending.removeAll()
    }

    /// Clears all active and pending jobs (for example, when halting on a storage error) and
    /// returns the jobs that were active.
    @discardableResult
    public mutating func halt() -> Set<DownloadJob> {
        let previouslyActive = active
        active.removeAll()
        pending.removeAll()
        return previouslyActive
    }

    /// Pops up to `availableSlots` jobs from `pending`, marks them active, and returns them.
    public mutating func takeNextBatch() -> [DownloadJob] {
        let count = min(availableSlots, pending.count)
        guard count > 0 else { return [] }
        let batch = Array(pending.prefix(count))
        pending.removeFirst(count)
        for job in batch {
            active.insert(job)
        }
        return batch
    }
}
