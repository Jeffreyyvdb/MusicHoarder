import Foundation

/// Coalesces rapid bursts of notifications into a single invocation per time window on a target
/// queue, while allowing explicit immediate triggers that cancel any pending coalesced delivery.
public final class NotificationCoalescer {
    private let delay: TimeInterval
    private let queue: DispatchQueue
    private let action: () -> Void
    private var pending: DispatchWorkItem?

    public init(
        delay: TimeInterval = 0.3,
        queue: DispatchQueue = .main,
        action: @escaping () -> Void
    ) {
        self.delay = delay
        self.queue = queue
        self.action = action
    }

    deinit {
        pending?.cancel()
    }

    /// Schedules `action` to run after `delay` if not already scheduled.
    public func schedule() {
        queue.async { [weak self] in
            guard let self, self.pending == nil else { return }
            let item = DispatchWorkItem { [weak self] in
                guard let self else { return }
                self.pending = nil
                self.action()
            }
            self.pending = item
            self.queue.asyncAfter(deadline: .now() + self.delay, execute: item)
        }
    }

    /// Cancels any pending coalesced invocation and runs `action` immediately on `queue`.
    public func triggerImmediately() {
        queue.async { [weak self] in
            guard let self else { return }
            self.pending?.cancel()
            self.pending = nil
            self.action()
        }
    }
}
