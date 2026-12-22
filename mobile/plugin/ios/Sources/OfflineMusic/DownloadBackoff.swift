import Foundation

/// When the download queue may ask the server again after it said it was busy.
///
/// A busy answer (429, 502, 503, 504) is about the server, not the song, so the whole queue waits.
/// Going on to the next song instead sent thousands of requests at a server that was refusing them,
/// and took the stream the listener was playing down with it.
///
/// Times are seconds on one monotonic clock, passed in by the caller.
public struct DownloadBackoff: Sendable {
    public static let firstPause: TimeInterval = 5
    public static let longestPause: TimeInterval = 300
    /// Busy answers one song may collect before it counts as failed, so a song the server can never
    /// deliver does not hold the queue back for good.
    public static let maxBusyAnswers = 10

    private var pausedUntil: TimeInterval = 0
    /// Pauses since the last song that arrived; each one doubles the next.
    private var pauses = 0
    private var busyAnswers: [DownloadJob: Int] = [:]

    public init() {}

    /// Seconds left before the queue may start a transfer; zero when it may now.
    public func remaining(at now: TimeInterval) -> TimeInterval {
        max(0, pausedUntil - now)
    }

    /// The server was too busy for `job`. Returns whether the song is worth asking for again.
    public mutating func serverBusy(_ job: DownloadJob, retryAfter: TimeInterval?, at now: TimeInterval) -> Bool {
        // Transfers that were already under way all come back busy together: that is one pause.
        var pause: TimeInterval = 0
        if remaining(at: now) == 0 {
            pause = Self.firstPause * pow(2, Double(min(pauses, 10)))
            pauses += 1
        }
        pausedUntil = max(pausedUntil, now + min(Self.longestPause, max(pause, retryAfter ?? 0)))

        let answers = busyAnswers[job, default: 0] + 1
        busyAnswers[job] = answers < Self.maxBusyAnswers ? answers : nil
        return answers < Self.maxBusyAnswers
    }

    /// `job` arrived: the server is keeping up again. A pause under way still runs out.
    public mutating func succeeded(_ job: DownloadJob) {
        pauses = 0
        busyAnswers[job] = nil
    }

    /// The seconds in a `Retry-After` header. Its date form is not read: this server never sends it.
    public static func retryAfter(_ header: String?) -> TimeInterval? {
        guard let header, let seconds = Int(header.trimmingCharacters(in: .whitespaces)), seconds > 0
        else { return nil }
        return TimeInterval(seconds)
    }
}
