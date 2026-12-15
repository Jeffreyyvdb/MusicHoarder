import CryptoKit
import Foundation
import UIKit
import WidgetBridge
import WidgetKit

/// The app's writes to the folder its Home Screen widgets read (`WidgetStore`), and the reload
/// that follows each one. The audio engine publishes what is playing, the `Widgets` plugin the
/// shelf. A build without an App Group has no store, and everything here does nothing.
///
/// All `WidgetStore` disk I/O runs on a dedicated serial `.utility` queue; `hasArt(_:)` and
/// agreeing-snapshot deduplication read `NSLock`-guarded in-memory state in O(1) without touching
/// disk on the main thread.
final class WidgetPublisher {
    static let shared = WidgetPublisher()

    /// Longest side of a stored cover, in pixels: enough for a medium widget's cover at 3x, and
    /// small enough to stay under WidgetKit's limit on an archived image.
    private static let artPixels: CGFloat = 512

    private let store: WidgetStore?
    private let queue = DispatchQueue(label: "com.musichoarder.widgets.io", qos: .utility)
    private let reloadTimelines: (String) -> Void
    private let reloadAllTimelines: () -> Void
    private let onIO: (() -> Void)?

    /// Guards in-memory caches for O(1) main-thread reads.
    private let cacheLock = NSLock()
    private var cachedArt = Set<ArtFile>()
    private var cachedNowPlaying: NowPlaying?
    private var cachedShelf: Shelf?
    private var pendingNowPlayingWrites = 0
    private var pendingShelfWrites = 0

    // Accessed exclusively on `queue`.
    private var lastNowPlaying: NowPlaying?
    private var lastShelf: Shelf?
    /// Covers stored for a shelf that is not written yet: pruning must leave them.
    private var shelfArt = Set<ArtFile>()

    /// Covers being encoded now, with whoever waits for each. Main thread only.
    private var storing: [ArtFile: [(Bool) -> Void]] = [:]

    init(
        store: WidgetStore? = WidgetStore.forThisBundle(),
        reloadTimelines: @escaping (String) -> Void = { WidgetCenter.shared.reloadTimelines(ofKind: $0) },
        reloadAllTimelines: @escaping () -> Void = { WidgetCenter.shared.reloadAllTimelines() },
        onIO: (() -> Void)? = nil
    ) {
        self.store = store
        self.reloadTimelines = reloadTimelines
        self.reloadAllTimelines = reloadAllTimelines
        self.onIO = onIO

        if let store {
            queue.async { [weak self] in
                guard let self else { return }
                self.onIO?()
                let art = store.storedArt()
                let nowPlaying = store.readNowPlaying()
                let shelf = store.readShelf()
                self.lastNowPlaying = nowPlaying
                self.lastShelf = shelf
                self.cacheLock.lock()
                self.cachedArt.formUnion(art)
                if self.cachedNowPlaying == nil { self.cachedNowPlaying = nowPlaying }
                if self.cachedShelf == nil { self.cachedShelf = shelf }
                self.cacheLock.unlock()
            }
        }
    }

    var hasSharedContainer: Bool { store != nil }

    /// The file a cover is kept under: the hash of its URL, so every track of an album shares
    /// one, and a file name says nothing about the server it came from.
    static func artFile(for cover: URL) -> ArtFile? {
        let digest = SHA256.hash(data: Data(cover.absoluteString.utf8))
        return ArtFile(sha256Hex: digest.map { String(format: "%02x", $0) }.joined())
    }

    func hasArt(_ art: ArtFile) -> Bool {
        cacheLock.lock()
        defer { cacheLock.unlock() }
        return cachedArt.contains(art)
    }

    /// Cheap to call often: a snapshot that says what is already stored writes nothing and
    /// reloads nothing. When `completion` is supplied, it runs on `DispatchQueue.main` once any
    /// queued write has finished on disk.
    func publish(_ nowPlaying: NowPlaying, completion: (() -> Void)? = nil) {
        guard let store else {
            completion?()
            return
        }
        cacheLock.lock()
        let skip = completion == nil
            && pendingNowPlayingWrites == 0
            && (cachedNowPlaying?.agrees(with: nowPlaying) ?? false)
        if !skip {
            pendingNowPlayingWrites += 1
        }
        cacheLock.unlock()
        if skip { return }

        queue.async { [weak self] in
            guard let self else {
                if let completion { DispatchQueue.main.async(execute: completion) }
                return
            }
            let changed: Bool
            if let last = self.lastNowPlaying, last.agrees(with: nowPlaying) {
                changed = false
            } else {
                self.onIO?()
                changed = store.write(nowPlaying)
                self.lastNowPlaying = nowPlaying
                if changed {
                    store.pruneArt(keeping: self.shelfArt)
                    let remaining = store.storedArt()
                    self.cacheLock.lock()
                    self.cachedArt = remaining
                    self.cacheLock.unlock()
                }
            }
            self.cacheLock.lock()
            self.cachedNowPlaying = self.lastNowPlaying
            self.pendingNowPlayingWrites -= 1
            self.cacheLock.unlock()
            if changed {
                self.reloadTimelines(WidgetKind.nowPlaying)
            }
            if let completion {
                DispatchQueue.main.async(execute: completion)
            }
        }
    }

    func publish(_ shelf: Shelf) {
        guard let store else { return }
        cacheLock.lock()
        pendingShelfWrites += 1
        cacheLock.unlock()

        queue.async { [weak self] in
            guard let self else { return }
            self.shelfArt = []
            let changed: Bool
            if self.lastShelf == shelf {
                changed = false
            } else {
                self.onIO?()
                changed = store.write(shelf)
                self.lastShelf = shelf
                if changed {
                    store.pruneArt()
                    let remaining = store.storedArt()
                    self.cacheLock.lock()
                    self.cachedArt = remaining
                    self.cacheLock.unlock()
                }
            }
            self.cacheLock.lock()
            self.cachedShelf = self.lastShelf
            self.pendingShelfWrites -= 1
            self.cacheLock.unlock()
            if changed {
                self.reloadTimelines(WidgetKind.lastPlayed)
            }
        }
    }

    /// The covers a shelf still being put together will name.
    func protect(_ art: Set<ArtFile>) {
        queue.async { [weak self] in
            self?.shelfArt = art
        }
    }

    /// No engine can be reached any more: the track stays on the widget, and its buttons open
    /// the app.
    func demote() {
        guard let store else { return }
        cacheLock.lock()
        pendingNowPlayingWrites += 1
        cacheLock.unlock()

        queue.async { [weak self] in
            guard let self else { return }
            let changed: Bool
            if let last = self.lastNowPlaying, last.demoted == last {
                changed = false
            } else {
                self.onIO?()
                changed = store.demoteNowPlaying()
                self.lastNowPlaying = self.lastNowPlaying?.demoted ?? store.readNowPlaying()
            }
            self.cacheLock.lock()
            self.cachedNowPlaying = self.lastNowPlaying
            self.pendingNowPlayingWrites -= 1
            self.cacheLock.unlock()
            if changed {
                self.reloadTimelines(WidgetKind.nowPlaying)
            }
        }
    }

    /// Sign-out, another account or another server: nothing of the old one stays.
    func clear() {
        guard let store else { return }
        cacheLock.lock()
        cachedArt.removeAll()
        cachedNowPlaying = nil
        cachedShelf = nil
        pendingNowPlayingWrites += 1
        pendingShelfWrites += 1
        cacheLock.unlock()

        queue.async { [weak self] in
            guard let self else { return }
            self.shelfArt = []
            self.onIO?()
            store.clear()
            self.lastNowPlaying = .nothing
            self.lastShelf = .empty
            self.cacheLock.lock()
            self.cachedArt.removeAll()
            self.cachedNowPlaying = .nothing
            self.cachedShelf = .empty
            self.pendingNowPlayingWrites -= 1
            self.pendingShelfWrites -= 1
            self.cacheLock.unlock()
            self.reloadAllTimelines()
        }
    }

    /// Keep `image` as `art`, scaled down. `done` hears whether the file is there afterwards.
    func keep(_ image: UIImage, as art: ArtFile, then done: @escaping (Bool) -> Void) {
        guard let store else { return done(false) }
        if hasArt(art) { return done(true) }
        if storing[art] != nil {
            storing[art]?.append(done)
            return
        }
        storing[art] = [done]
        DispatchQueue.global(qos: .utility).async { [weak self] in
            let jpeg = Self.jpeg(image)
            guard let self else {
                DispatchQueue.main.async { done(false) }
                return
            }
            self.queue.async { [weak self] in
                guard let self else {
                    DispatchQueue.main.async { done(false) }
                    return
                }
                let stored: Bool
                if let jpeg {
                    self.onIO?()
                    stored = store.storeArt(jpeg, as: art)
                } else {
                    stored = false
                }
                if stored {
                    self.cacheLock.lock()
                    self.cachedArt.insert(art)
                    self.cacheLock.unlock()
                }
                DispatchQueue.main.async {
                    let waiting = self.storing.removeValue(forKey: art) ?? []
                    waiting.forEach { $0(stored) }
                }
            }
        }
    }

    /// Waits for all previously queued I/O to finish before invoking `completion` on main.
    func flush(completion: @escaping () -> Void) {
        queue.async {
            DispatchQueue.main.async(execute: completion)
        }
    }

    private static func jpeg(_ image: UIImage) -> Data? {
        let pixels = CGSize(width: image.size.width * image.scale,
                            height: image.size.height * image.scale)
        let longest = max(pixels.width, pixels.height)
        guard longest > 0 else { return nil }
        let shrink = min(1, artPixels / longest)
        let size = CGSize(width: max(1, (pixels.width * shrink).rounded()),
                          height: max(1, (pixels.height * shrink).rounded()))
        let format = UIGraphicsImageRendererFormat()
        format.scale = 1
        format.opaque = true
        return UIGraphicsImageRenderer(size: size, format: format)
            .jpegData(withCompressionQuality: 0.85) { _ in
                image.draw(in: CGRect(origin: .zero, size: size))
            }
    }
}
