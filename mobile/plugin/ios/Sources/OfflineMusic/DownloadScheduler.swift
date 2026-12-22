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
    private var pendingStorage: [DownloadJob] = []
    private var pendingHead: Int = 0
    private var pendingSet: Set<DownloadJob> = []

    public init(maxConcurrent: Int = defaultMaxConcurrent) {
        self.maxConcurrent = max(1, maxConcurrent)
    }

    /// Remaining pending jobs in dispatch priority order.
    public var pending: [DownloadJob] {
        guard pendingHead < pendingStorage.count, !pendingSet.isEmpty else { return [] }
        return pendingStorage[pendingHead...].filter { pendingSet.contains($0) }
    }

    public var availableSlots: Int {
        max(0, maxConcurrent - active.count)
    }

    public var hasPendingToStart: Bool {
        availableSlots > 0 && !pendingSet.isEmpty
    }

    /// Replaces tracked active and pending jobs from the latest wanted set and live tasks.
    public mutating func reconcile(wanted: Set<DownloadJob>, active live: Set<DownloadJob>) {
        active = live
        let ordered = wanted
            .filter { !live.contains($0) }
            .sorted(by: DownloadJob.isOrderedBefore)
        pendingStorage = ordered
        pendingHead = 0
        pendingSet = Set(ordered)
    }

    /// Drops any active or pending jobs that are no longer wanted.
    public mutating func prune(wanted: Set<DownloadJob>) {
        active = active.intersection(wanted)
        pendingSet = pendingSet.intersection(wanted)
        if pendingSet.isEmpty {
            pendingStorage.removeAll()
            pendingHead = 0
        } else {
            pendingStorage = pendingStorage[pendingHead...].filter { pendingSet.contains($0) }
            pendingHead = 0
        }
    }

    /// Marks a job finished (or unstartable), freeing its active slot in O(1).
    public mutating func complete(_ job: DownloadJob) {
        active.remove(job)
        pendingSet.remove(job)
        if pendingSet.isEmpty && !pendingStorage.isEmpty {
            pendingStorage.removeAll()
            pendingHead = 0
        }
    }

    /// Clears all pending jobs (for example, when switching accounts).
    public mutating func clearPending() {
        pendingStorage.removeAll()
        pendingHead = 0
        pendingSet.removeAll()
    }

    /// Clears all active and pending jobs (for example, when halting on a storage error) and
    /// returns the jobs that were active.
    @discardableResult
    public mutating func halt() -> Set<DownloadJob> {
        let previouslyActive = active
        active.removeAll()
        pendingStorage.removeAll()
        pendingHead = 0
        pendingSet.removeAll()
        return previouslyActive
    }

    /// Pops up to `availableSlots` jobs from `pending`, marks them active, and returns them.
    public mutating func takeNextBatch() -> [DownloadJob] {
        let limit = availableSlots
        guard limit > 0, !pendingSet.isEmpty else { return [] }
        var batch: [DownloadJob] = []
        batch.reserveCapacity(min(limit, pendingSet.count))
        while batch.count < limit, !pendingSet.isEmpty, pendingHead < pendingStorage.count {
            let job = pendingStorage[pendingHead]
            pendingHead += 1
            guard pendingSet.remove(job) != nil else { continue }
            active.insert(job)
            batch.append(job)
        }
        compactPendingIfNeeded()
        return batch
    }

    private mutating func compactPendingIfNeeded() {
        if pendingSet.isEmpty || pendingHead >= pendingStorage.count {
            pendingStorage.removeAll()
            pendingHead = 0
            pendingSet.removeAll()
        } else if pendingHead > pendingStorage.count / 2 {
            pendingStorage.removeFirst(pendingHead)
            pendingHead = 0
        }
    }
}
