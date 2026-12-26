import AVFoundation
import Capacitor
import UIKit
import XCTest
@testable import NativeAudioPlugin
import OfflineMusic
import WidgetBridge

final class NativeAudioPluginTests: XCTestCase {
    private let artA = ArtFile(sha256Hex: String(repeating: "aa", count: 32))!
    private let artB = ArtFile(sha256Hex: String(repeating: "bb", count: 32))!
    private let asOf = Date(timeIntervalSince1970: 1_763_337_600)

    private func temporaryStore() -> WidgetStore {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("widget-publisher-tests-\(UUID().uuidString)", isDirectory: true)
        addTeardownBlock { try? FileManager.default.removeItem(at: root) }
        return WidgetStore(root: root)
    }

    private func temporaryOutbox() -> SkipOutbox {
        let folder = FileManager.default.temporaryDirectory
            .appendingPathComponent("skip-coordinator-tests-\(UUID().uuidString)", isDirectory: true)
        addTeardownBlock { try? FileManager.default.removeItem(at: folder) }
        return SkipOutbox(file: folder.appendingPathComponent("skips.json"))
    }

    private func makeTestImage(color: UIColor = .systemBlue) -> UIImage {
        let format = UIGraphicsImageRendererFormat()
        format.scale = 1
        return UIGraphicsImageRenderer(size: CGSize(width: 8, height: 8), format: format).image { ctx in
            color.setFill()
            ctx.fill(CGRect(x: 0, y: 0, width: 8, height: 8))
        }
    }

    private func trackSnapshot(
        title: String = "Song",
        art: ArtFile? = nil,
        playing: Bool = true,
        position: Double = 10,
        at date: Date? = nil
    ) -> NowPlaying {
        .track(
            TrackInfo(title: title, artist: "Artist", album: "Album", art: art),
            .background(Transport(
                playing: playing,
                position: position,
                duration: 200,
                rate: 1,
                asOf: date ?? asOf,
                canNext: true,
                canPrevious: false
            ))
        )
    }

    private func flush(_ publisher: WidgetPublisher) {
        let done = expectation(description: "flush widget publisher")
        publisher.flush { done.fulfill() }
        wait(for: [done], timeout: 5)
    }

    private final class IOProbe {
        private let lock = NSLock()
        private(set) var calls = 0
        private(set) var sawMainThread = false

        func record() {
            lock.lock()
            calls += 1
            if Thread.isMainThread { sawMainThread = true }
            lock.unlock()
        }
    }

    private func makeEngine(store: WidgetStore) -> AudioEngine {
        let publisher = WidgetPublisher(store: store, reloadTimelines: { _ in }, reloadAllTimelines: {})
        let skips = SkipOutboxCoordinator(outbox: temporaryOutbox())
        let engine = AudioEngine(widgets: publisher, skips: skips, localArtLookup: { _ in nil })
        addTeardownBlock { engine.shutdown() }
        return engine
    }

    // MARK: - WidgetPublisher

    func testWidgetPublisherRunsDiskIOOffMainThreadAndSeedsArtCache() throws {
        let store = temporaryStore()
        XCTAssertTrue(store.storeArt(Data([0xFF, 0xD8]), as: artA))

        let probe = IOProbe()
        let publisher = WidgetPublisher(
            store: store,
            reloadTimelines: { _ in },
            reloadAllTimelines: {},
            onIO: probe.record
        )
        flush(publisher)

        XCTAssertGreaterThanOrEqual(probe.calls, 1)
        XCTAssertFalse(probe.sawMainThread)
        XCTAssertTrue(publisher.hasArt(artA))
        XCTAssertFalse(publisher.hasArt(artB))

        // Removing the art folder proves hasArt reads purely from the in-memory cache without disk I/O.
        try FileManager.default.removeItem(at: store.root.appendingPathComponent("art", isDirectory: true))
        XCTAssertTrue(publisher.hasArt(artA))
    }

    func testWidgetPublisherSkipsAgreeingNowPlayingWritesAndReloads() {
        let store = temporaryStore()
        let lock = NSLock()
        let probe = IOProbe()
        var reloads: [String] = []

        let publisher = WidgetPublisher(
            store: store,
            reloadTimelines: { kind in
                lock.lock()
                reloads.append(kind)
                lock.unlock()
            },
            reloadAllTimelines: {},
            onIO: probe.record
        )
        flush(publisher)
        let baselineIO = probe.calls

        // First publish writes to disk and reloads NowPlaying once.
        let initial = trackSnapshot(position: 10, at: asOf)
        publisher.publish(initial)
        flush(publisher)
        XCTAssertEqual(reloads, [WidgetKind.nowPlaying])
        XCTAssertEqual(probe.calls, baselineIO + 1)

        // Second publish with an agreeing snapshot (2s later, +2s position) does zero extra writes or reloads.
        let agreeing = trackSnapshot(position: 12, at: asOf.addingTimeInterval(2))
        publisher.publish(agreeing)
        flush(publisher)
        XCTAssertEqual(reloads, [WidgetKind.nowPlaying])
        XCTAssertEqual(probe.calls, baselineIO + 1)

        // Two back-to-back agreeing publishes while queued also write and reload only once.
        let sought = trackSnapshot(position: 90, at: asOf.addingTimeInterval(2))
        let soughtAgreeing = trackSnapshot(position: 90.5, at: asOf.addingTimeInterval(2.5))
        publisher.publish(sought)
        publisher.publish(soughtAgreeing)
        flush(publisher)
        XCTAssertEqual(reloads, [WidgetKind.nowPlaying, WidgetKind.nowPlaying])
        XCTAssertEqual(probe.calls, baselineIO + 2)
        XCTAssertFalse(probe.sawMainThread)
    }

    func testWidgetPublisherKeepDeduplicatesAndUpdatesArtCacheOnPruneAndClear() throws {
        let store = temporaryStore()
        let lock = NSLock()
        let probe = IOProbe()
        var reloads: [String] = []
        var clearReloads = 0

        let publisher = WidgetPublisher(
            store: store,
            reloadTimelines: { kind in
                lock.lock()
                reloads.append(kind)
                lock.unlock()
            },
            reloadAllTimelines: {
                lock.lock()
                clearReloads += 1
                lock.unlock()
            },
            onIO: probe.record
        )
        flush(publisher)
        let baselineIO = probe.calls

        // Concurrent keep calls for the same ArtFile deduplicate to one disk write and notify both on main.
        let firstDone = expectation(description: "first keep")
        let secondDone = expectation(description: "second keep")
        let image = makeTestImage()
        publisher.keep(image, as: artA) { ok in
            XCTAssertTrue(Thread.isMainThread)
            XCTAssertTrue(ok)
            firstDone.fulfill()
        }
        publisher.keep(image, as: artA) { ok in
            XCTAssertTrue(Thread.isMainThread)
            XCTAssertTrue(ok)
            secondDone.fulfill()
        }
        wait(for: [firstDone, secondDone], timeout: 5)
        XCTAssertEqual(probe.calls, baselineIO + 1)
        XCTAssertTrue(publisher.hasArt(artA))

        // Publishing the same shelf twice writes and reloads only once.
        let item = try XCTUnwrap(ShelfItem(id: "alb-1", title: "Album", subtitle: "Artist", art: artA, path: "/album/1"))
        let shelf = Shelf(items: [item])
        publisher.publish(shelf)
        flush(publisher)
        XCTAssertEqual(reloads, [WidgetKind.lastPlayed])
        let afterFirstShelfIO = probe.calls

        publisher.publish(shelf)
        flush(publisher)
        XCTAssertEqual(reloads, [WidgetKind.lastPlayed])
        XCTAssertEqual(probe.calls, afterFirstShelfIO)

        // Clearing removes all files and resets cachedArt.
        publisher.clear()
        flush(publisher)
        XCTAssertFalse(publisher.hasArt(artA))
        XCTAssertEqual(clearReloads, 1)
        XCTAssertEqual(store.readNowPlaying(), .nothing)
        XCTAssertEqual(store.readShelf(), .empty)
        XCTAssertFalse(probe.sawMainThread)
    }

    // MARK: - SkipOutboxCoordinator

    func testSkipOutboxCoordinatorRunsAllIOOffMainThread() {
        let outbox = temporaryOutbox()
        let probe = IOProbe()

        let coordinator = SkipOutboxCoordinator(outbox: outbox, onIO: probe.record)

        var firstId = ""
        coordinator.append(songId: 10, accountId: "acct", position: 12.5, source: "widget", at: asOf)
        coordinator.append(songId: 20, accountId: "acct", position: 30, source: "system", at: asOf)

        let pendingDone = expectation(description: "pending")
        coordinator.pending { entries in
            XCTAssertTrue(Thread.isMainThread)
            XCTAssertEqual(entries.compactMap { $0["songId"] as? Int }, [10, 20])
            firstId = entries.first?["id"] as? String ?? ""
            pendingDone.fulfill()
        }
        wait(for: [pendingDone], timeout: 5)

        let forgetDone = expectation(description: "forget")
        coordinator.forget(ids: [firstId]) {
            XCTAssertTrue(Thread.isMainThread)
            forgetDone.fulfill()
        }
        wait(for: [forgetDone], timeout: 5)

        let afterForgetDone = expectation(description: "pending after forget")
        coordinator.pending { entries in
            XCTAssertEqual(entries.compactMap { $0["songId"] as? Int }, [20])
            afterForgetDone.fulfill()
        }
        wait(for: [afterForgetDone], timeout: 5)

        let forgetAllDone = expectation(description: "forgetAll")
        coordinator.forgetAll {
            XCTAssertTrue(Thread.isMainThread)
            forgetAllDone.fulfill()
        }
        wait(for: [forgetAllDone], timeout: 5)

        let emptyDone = expectation(description: "pending empty")
        coordinator.pending { entries in
            XCTAssertTrue(entries.isEmpty)
            emptyDone.fulfill()
        }
        wait(for: [emptyDone], timeout: 5)

        XCTAssertEqual(probe.calls, 7)
        XCTAssertFalse(probe.sawMainThread)
    }

    // MARK: - AudioEngine

    func testAudioEngineLoadArtworkDiscardsStaleLocalDecodesOffMain() {
        let store = temporaryStore()
        let publisher = WidgetPublisher(store: store, reloadTimelines: { _ in }, reloadAllTimelines: {})
        let skips = SkipOutboxCoordinator(outbox: temporaryOutbox())

        let coverUrlA = URL(string: "https://music.example.com/covers/a.jpg")!
        let coverUrlB = URL(string: "https://music.example.com/covers/b.jpg")!
        let localA = URL(fileURLWithPath: "/tmp/cover-a.jpg")
        let localB = URL(fileURLWithPath: "/tmp/cover-b.jpg")
        let imageA = makeTestImage(color: .systemRed)
        let imageB = makeTestImage(color: .systemGreen)

        let trackADecodeStarted = expectation(description: "track A decode started")
        let trackADecodeFinished = expectation(description: "track A decode finished")
        let allowTrackAFinish = DispatchSemaphore(value: 0)
        defer { allowTrackAFinish.signal() }
        let lock = NSLock()
        var sawMainThread = false

        let engine = AudioEngine(
            widgets: publisher,
            skips: skips,
            localArtLookup: { url in
                if url == coverUrlA { return localA }
                if url == coverUrlB { return localB }
                return nil
            },
            decodeImage: { file in
                if Thread.isMainThread {
                    lock.lock()
                    sawMainThread = true
                    lock.unlock()
                }
                if file == localA {
                    trackADecodeStarted.fulfill()
                    allowTrackAFinish.wait()
                    trackADecodeFinished.fulfill()
                    return imageA
                }
                if file == localB {
                    return imageB
                }
                return nil
            }
        )
        addTeardownBlock { engine.shutdown() }

        let trackA = Track(
            url: URL(string: "https://music.example.com/tracks/1")!,
            title: "Track A", artist: "Artist", album: "Album A",
            artworkUrl: coverUrlA, songId: 1, accountId: "acct"
        )
        let trackB = Track(
            url: URL(string: "https://music.example.com/tracks/2")!,
            title: "Track B", artist: "Artist", album: "Album B",
            artworkUrl: coverUrlB, songId: 2, accountId: "acct"
        )

        engine.load(trackA, position: 0, autoplay: false, loadId: 1, seq: 1)
        wait(for: [trackADecodeStarted], timeout: 5)

        // Rapidly switch to Track B while Track A's local cover is still decoding.
        engine.load(trackB, position: 0, autoplay: false, loadId: 2, seq: 2)

        // Wait until Track B's artwork has been assigned on the main thread.
        let deadline = Date().addingTimeInterval(5)
        while engine.artwork?.url != coverUrlB && Date() < deadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.01))
        }
        XCTAssertEqual(engine.artwork?.url, coverUrlB)

        // Now allow Track A's stale decode to finish and dispatch back to main.
        allowTrackAFinish.signal()
        wait(for: [trackADecodeFinished], timeout: 5)
        let settled = expectation(description: "main after stale track A")
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.1) { settled.fulfill() }
        wait(for: [settled], timeout: 5)

        // Track B's artwork must remain active; Track A must have been discarded.
        XCTAssertEqual(engine.artwork?.url, coverUrlB)
        XCTAssertFalse(sawMainThread)
    }

    func testAudioEngineWidgetCommandWritesNowPlayingBeforeDone() {
        let store = temporaryStore()
        let engine = makeEngine(store: store)

        let track = Track(
            url: URL(string: "https://music.example.com/tracks/99")!,
            title: "Widget Song", artist: "Widget Artist", album: "Widget Album",
            artworkUrl: nil, songId: 99, accountId: "acct"
        )
        let delegate = RecordingAudioEngineDelegate()
        loadAndWait(engine, delegate: delegate, track: track, autoplay: false, loadId: 1)
        // Exercise the native widget fallback after the track has loaded and the page detaches.
        engine.delegate = nil

        let done = expectation(description: "widget command done")
        engine.widgetCommand(.pause) { carriedOut in
            XCTAssertTrue(Thread.isMainThread)
            XCTAssertTrue(carriedOut)
            if case .track(let info, .background(let transport)) = store.readNowPlaying() {
                XCTAssertEqual(info.title, "Widget Song")
                XCTAssertFalse(transport.playing)
            } else {
                XCTFail("Expected written now-playing snapshot on disk before widgetCommand completion")
            }
            done.fulfill()
        }
        wait(for: [done], timeout: 5)
    }

    private final class RecordingAudioEngineDelegate: AudioEngineDelegate {
        var events: [(event: String, data: [String: Any])] = []
        var onState: (([String: Any]) -> Void)?

        func audioEngine(_ engine: AudioEngine, didEmit event: String, data: [String: Any]) {
            events.append((event, data))
            if event == "state" {
                onState?(data)
            }
        }

        func audioEngineCookies(_ engine: AudioEngine, completion: @escaping ([HTTPCookie]) -> Void) {
            completion([])
        }
    }

    private func loadAndWait(
        _ engine: AudioEngine,
        delegate: RecordingAudioEngineDelegate,
        track: Track,
        autoplay: Bool,
        loadId: Int
    ) {
        let loadStateEmitted = expectation(description: "initial trackChanged state emitted")
        loadStateEmitted.assertForOverFulfill = false
        delegate.onState = { _ in
            loadStateEmitted.fulfill()
        }
        engine.delegate = delegate
        engine.load(track, position: 0, autoplay: autoplay, loadId: loadId, seq: 1)
        // Wait for the async cookie callback and initial trackChanged() state emission.
        wait(for: [loadStateEmitted], timeout: 5)
    }

    func testAudioEngineSlimTickPayloadsOmitTrailAndUpcomingWhileGetStateIncludesBoth() throws {
        let store = temporaryStore()
        let engine = makeEngine(store: store)
        let delegate = RecordingAudioEngineDelegate()

        let firstTrack = Track(
            url: URL(string: "https://music.example.com/tracks/1")!,
            title: "Track 1", artist: "Artist", album: "Album",
            artworkUrl: nil, songId: 1, accountId: "acct"
        )
        loadAndWait(engine, delegate: delegate, track: firstTrack, autoplay: false, loadId: 10)
        delegate.onState = nil

        // The first state event is emitted synchronously by trackChanged(); subsequent async KVO
        // callbacks (such as playbackStatusChanged) emit slim payloads without trail.
        let loadEvent = try XCTUnwrap(delegate.events.first { $0.event == "state" })
        XCTAssertEqual(loadEvent.data["trail"] as? [String], [firstTrack.url.absoluteString])
        XCTAssertNil(loadEvent.data["upcoming"], "Pushed track-load state must omit upcoming")

        // Measure 1 Hz tick payload size with 0 upcoming tracks.
        delegate.events.removeAll()
        engine.emitState()
        let emptyQueueTick = try XCTUnwrap(delegate.events.first { $0.event == "state" })
        XCTAssertEqual(emptyQueueTick.data["loadId"] as? Int, 10)
        XCTAssertEqual(emptyQueueTick.data["seq"] as? Int, 1)
        XCTAssertEqual(emptyQueueTick.data["index"] as? Int, 0)
        XCTAssertNil(emptyQueueTick.data["trail"], "1 Hz tick must omit trail")
        XCTAssertNil(emptyQueueTick.data["upcoming"], "1 Hz tick must omit upcoming")
        let emptyTickBytes = try JSONSerialization.data(
            withJSONObject: emptyQueueTick.data,
            options: [.sortedKeys]
        ).count

        // Queue maxUpcoming (100) tracks and verify 1 Hz tick stays slim and O(1) while getState returns full snapshot.
        let queued = (2...101).map { index in
            Track(
                url: URL(string: "https://music.example.com/tracks/\(index)")!,
                title: "Track \(index)", artist: "Artist", album: "Album",
                artworkUrl: nil, songId: index, accountId: "acct"
            )
        }
        engine.setUpcoming(queued, loadId: 10, after: 0)

        let fullSnapshot = engine.state()
        XCTAssertEqual(fullSnapshot["trail"] as? [String], [firstTrack.url.absoluteString])
        XCTAssertEqual((fullSnapshot["upcoming"] as? [String])?.count, AudioEngine.maxUpcoming)

        delegate.events.removeAll()
        engine.emitState()
        let fullQueueTick = try XCTUnwrap(delegate.events.first { $0.event == "state" })
        XCTAssertNil(fullQueueTick.data["trail"], "1 Hz tick must omit trail even with queued tracks")
        XCTAssertNil(fullQueueTick.data["upcoming"], "1 Hz tick must omit upcoming even with 100 queued tracks")
        let fullQueueTickBytes = try JSONSerialization.data(
            withJSONObject: fullQueueTick.data,
            options: [.sortedKeys]
        ).count
        XCTAssertEqual(fullQueueTickBytes, emptyTickBytes, "1 Hz tick payload size must remain O(1)")

        // Transport-only updates (pause) must also omit trail and upcoming.
        delegate.events.removeAll()
        engine.pause(seq: 2)
        let pauseEvent = try XCTUnwrap(delegate.events.first { $0.event == "state" })
        XCTAssertEqual(pauseEvent.data["seq"] as? Int, 2)
        XCTAssertNil(pauseEvent.data["trail"], "Transport-only pause must omit trail")
        XCTAssertNil(pauseEvent.data["upcoming"], "Transport-only pause must omit upcoming")
    }

    func testAudioEngineSleepTimerSchedulesPausesAndClearsOnStop() throws {
        let store = temporaryStore()
        let engine = makeEngine(store: store)
        let delegate = RecordingAudioEngineDelegate()

        let track = Track(
            url: URL(string: "https://music.example.com/tracks/sleep-1")!,
            title: "Sleep Track", artist: "Artist", album: "Album",
            artworkUrl: nil, songId: 1, accountId: "acct"
        )
        loadAndWait(engine, delegate: delegate, track: track, autoplay: true, loadId: 20)

        // End-of-track mode is stored and cleared on stop().
        engine.setSleepTimer(mode: "end_of_track", endsAtMs: nil)
        XCTAssertEqual(engine.sleepTimerMode, .endOfTrack)

        // Duration timer fires pause when its deadline elapses. Ignore any earlier "paused"
        // state emitted if AVPlayer fails the unreachable test URL before the timer fires.
        let pausedByTimer = expectation(description: "sleep timer paused playback")
        var fulfilledPause = false
        delegate.onState = { data in
            if !fulfilledPause,
               (data["status"] as? String) == "paused",
               engine.sleepTimerMode == .off
            {
                fulfilledPause = true
                pausedByTimer.fulfill()
            }
        }
        let shortDeadlineMs = (Date().timeIntervalSince1970 + 0.08) * 1000.0
        engine.setSleepTimer(mode: "duration", endsAtMs: shortDeadlineMs)
        XCTAssertEqual(engine.sleepTimerMode, .duration)
        wait(for: [pausedByTimer], timeout: 3)
        delegate.onState = nil
        XCTAssertEqual(engine.sleepTimerMode, .off)

        // stop() clears a scheduled timer so no stale pause fires later.
        let futureDeadlineMs = (Date().timeIntervalSince1970 + 60.0) * 1000.0
        engine.setSleepTimer(mode: "duration", endsAtMs: futureDeadlineMs)
        XCTAssertEqual(engine.sleepTimerMode, .duration)
        engine.stop()
        XCTAssertEqual(engine.sleepTimerMode, .off)
    }

    // MARK: - DownloadsPlugin Payloads

    func testDownloadsPluginLibraryPayloadDefaultAndCompactModes() throws {
        let coverURL = "https://music.example.com/covers/album.jpg"
        let localCover = URL(fileURLWithPath: "/tmp/local-cover.jpg")
        var song = DownloadSong(
            id: 42,
            url: "https://music.example.com/songs/42/stream",
            title: "Track 42",
            artist: "Artist",
            album: "Album",
            artwork: coverURL,
            duration: 215.5,
            fileExtension: "flac"
        )
        song.state = .ready
        song.bytes = 12_345_678
        let collection = DownloadCollection(
            id: "album:1",
            title: "Album",
            subtitle: "Artist",
            artwork: coverURL,
            songIds: [42]
        )
        let snapshot = DownloadSnapshot(
            owner: "https://music.example.com|me",
            songs: [song],
            collections: [collection],
            readyBytes: 12_345_678,
            waitsForWifi: false,
            artByCoverURL: [coverURL: localCover],
            version: 7
        )

        var portableLookups = 0
        let resolver: (URL) -> String? = { file in
            portableLookups += 1
            return "capacitor://localhost/_capacitor_file_\(file.path)"
        }

        // Default (compact: false) preserves all existing fields for offline.js / OfflinePlayer.
        let full = DownloadsPlugin.libraryPayload(from: snapshot, compact: false, portablePath: resolver)
        XCTAssertEqual(full["owner"] as? String, "https://music.example.com|me")
        XCTAssertNil(DownloadsPlugin.libraryPayload(from: .empty(version: 0))["owner"])
        XCTAssertEqual(full["version"] as? Int, 7)
        XCTAssertEqual(full["bytes"] as? Double, 12_345_678)
        XCTAssertEqual(full["waitsForWifi"] as? Bool, false)
        let fullSongs = try XCTUnwrap(full["songs"] as? [Any]).compactMap { $0 as? [String: Any] }
        XCTAssertEqual(fullSongs.count, 1)
        XCTAssertEqual(fullSongs[0]["id"] as? Int, 42)
        XCTAssertEqual(fullSongs[0]["url"] as? String, song.url)
        XCTAssertEqual(fullSongs[0]["duration"] as? Double, 215.5)
        XCTAssertEqual(fullSongs[0]["artwork"] as? String, coverURL)
        XCTAssertEqual(fullSongs[0]["cover"] as? String, "capacitor://localhost/_capacitor_file_/tmp/local-cover.jpg")
        let fullCollections = try XCTUnwrap(full["collections"] as? [Any]).compactMap { $0 as? [String: Any] }
        XCTAssertEqual(fullCollections[0]["cover"] as? String, "capacitor://localhost/_capacitor_file_/tmp/local-cover.jpg")
        XCTAssertEqual(portableLookups, 1) // cached across song and collection

        // Compact mode omits url, duration, artwork, and cover and skips portablePath lookups.
        portableLookups = 0
        let compact = DownloadsPlugin.libraryPayload(from: snapshot, compact: true, portablePath: resolver)
        XCTAssertEqual(compact["version"] as? Int, 7)
        let compactSongs = try XCTUnwrap(compact["songs"] as? [Any]).compactMap { $0 as? [String: Any] }
        XCTAssertEqual(compactSongs.count, 1)
        XCTAssertEqual(compactSongs[0]["id"] as? Int, 42)
        XCTAssertEqual(compactSongs[0]["state"] as? String, "ready")
        XCTAssertNil(compactSongs[0]["url"])
        XCTAssertNil(compactSongs[0]["duration"])
        XCTAssertNil(compactSongs[0]["artwork"])
        XCTAssertNil(compactSongs[0]["cover"])
        let compactCollections = try XCTUnwrap(compact["collections"] as? [Any]).compactMap { $0 as? [String: Any] }
        XCTAssertNil(compactCollections[0]["cover"])
        XCTAssertEqual(portableLookups, 0)
    }

    func testDownloadsPluginDeltaPayloadIncludesExpectedFields() throws {
        var song = DownloadSong(
            id: 9,
            url: "https://music.example.com/songs/9/stream",
            title: "Song 9",
            artist: "Artist",
            album: "Album",
            artwork: "https://music.example.com/covers/9.jpg",
            duration: 180,
            fileExtension: "flac"
        )
        song.state = .ready
        song.bytes = 5_000_000

        let delta = DownloadDelta(
            version: 12,
            baseVersion: 10,
            fullSync: false,
            songs: [song],
            removedSongIds: [4, 5],
            collections: nil,
            bytes: 5_000_000,
            waitsForWifi: true,
            coverArrived: true
        )
        let payload = DownloadsPlugin.deltaPayload(from: delta)
        XCTAssertEqual(payload["version"] as? Int, 12)
        XCTAssertEqual(payload["baseVersion"] as? Int, 10)
        XCTAssertEqual(payload["bytes"] as? Double, 5_000_000)
        XCTAssertEqual(payload["waitsForWifi"] as? Bool, true)
        XCTAssertEqual(payload["fullSync"] as? Bool, false)
        XCTAssertEqual(payload["coverArrived"] as? Bool, true)
        XCTAssertNil(payload["collections"])
        let songs = try XCTUnwrap(payload["songs"] as? [Any]).compactMap { $0 as? [String: Any] }
        XCTAssertEqual(songs.count, 1)
        XCTAssertEqual(songs[0]["id"] as? Int, 9)
        XCTAssertEqual(songs[0]["state"] as? String, "ready")
        XCTAssertNil(songs[0]["url"])
        let removed = try XCTUnwrap(payload["removedSongIds"] as? [Any]).compactMap { $0 as? Int }
        XCTAssertEqual(removed, [4, 5])
    }

    // MARK: - ShellServerPlugin

    func testShellServerParseDefaultsSchemelessInputsToHTTPS() {
        XCTAssertEqual(
            ShellServerPlugin.parse("music.example.com"),
            .valid(URL(string: "https://music.example.com")!)
        )
        XCTAssertEqual(
            ShellServerPlugin.parse("  https://MUSIC.example.com:8443/overview  "),
            .valid(URL(string: "https://music.example.com:8443")!)
        )
        XCTAssertEqual(
            ShellServerPlugin.parse("192.168.1.50:3000"),
            .valid(URL(string: "https://192.168.1.50:3000")!)
        )
    }

    func testShellServerParseAllowsPrivateLanHTTP() throws {
        let cases: [(String, String)] = [
            ("http://10.0.0.5:3000", "http://10.0.0.5:3000"),
            ("http://172.16.0.1:3000", "http://172.16.0.1:3000"),
            ("http://172.31.255.254:3000", "http://172.31.255.254:3000"),
            ("http://192.168.1.50:3000/overview", "http://192.168.1.50:3000"),
            ("http://169.254.10.1:3000", "http://169.254.10.1:3000"),
            ("http://100.64.0.1:3000", "http://100.64.0.1:3000"),
            ("http://100.127.255.254:3000", "http://100.127.255.254:3000"),
            ("http://127.0.0.1:3000", "http://127.0.0.1:3000"),
            ("http://localhost:3000", "http://localhost:3000"),
            ("http://music.localhost:3000", "http://music.localhost:3000"),
            ("http://nas.local:3000", "http://nas.local:3000"),
            ("HTTP://NAS.LOCAL:3000/login", "http://nas.local:3000"),
            ("http://[::1]:3000", "http://[::1]:3000"),
            ("http://[fc00::1]:3000", "http://[fc00::1]:3000"),
            ("http://[fd7a:115c:a1e0::1]:3000", "http://[fd7a:115c:a1e0::1]:3000"),
            ("http://[fe80::1]:3000", "http://[fe80::1]:3000"),
            ("http://[::ffff:192.168.1.50]:3000", "http://[::ffff:192.168.1.50]:3000"),
        ]
        for (input, expected) in cases {
            XCTAssertEqual(ShellServerPlugin.parse(input), .valid(URL(string: expected)!), input)
            XCTAssertTrue(ShellServerPlugin.isAllowedServerURL(try XCTUnwrap(URL(string: input))), input)
        }
    }

    func testShellServerParseRejectsPublicHTTP() throws {
        let publicURLs = [
            "http://music.example.com",
            "http://music.example.com:3000",
            "http://8.8.8.8:3000",
            "http://93.184.216.34",
            "http://172.15.255.255:3000",
            "http://172.32.0.1:3000",
            "http://100.63.255.255:3000",
            "http://100.128.0.1:3000",
            "http://[2606:4700::1111]:3000",
            "http://[::ffff:8.8.8.8]:3000",
            "http://local:3000",
        ]
        for url in publicURLs {
            XCTAssertEqual(ShellServerPlugin.parse(url), .publicHTTP, url)
            XCTAssertFalse(ShellServerPlugin.isAllowedServerURL(try XCTUnwrap(URL(string: url))), url)
        }
    }

    func testShellServerParseRejectsInvalidInputs() {
        let invalidURLs = [
            "",
            "   ",
            "ftp://192.168.1.50",
            "http://",
            "https://",
            "http://.local",
            "http://192.168.1.50:99999",
            "http://192.168.1.50 3000",
        ]
        for url in invalidURLs {
            XCTAssertEqual(ShellServerPlugin.parse(url), .invalid, url)
        }
    }

    func testShellServerStorageKey() {
        XCTAssertEqual(ShellServerPlugin.storageKey, "MusicHoarderServerURL")
    }

    func testShellServerIsAllowedServerURLAllowsHTTPS() throws {
        let httpsURLs = [
            "https://music.example.com",
            "https://MUSIC.example.com:8443/overview",
            "https://192.168.1.50:3000",
            "https://[2606:4700::1111]:8443",
        ]
        for raw in httpsURLs {
            let url = try XCTUnwrap(URL(string: raw), raw)
            XCTAssertTrue(ShellServerPlugin.isAllowedServerURL(url), raw)
        }
    }

    func testShellServerIsAllowedServerURLRejectsPublicHTTPNonHTTPAndEmptyHost() throws {
        let disallowedURLs = [
            "http://.local:3000",
            "ftp://192.168.1.50",
            "javascript://music.example.com/%0aalert(1)",
            "file:///tmp/index.html",
            "musichoarder://auth",
            "https:///overview",
            "http:///overview",
            "/overview",
        ]
        for raw in disallowedURLs {
            let url = try XCTUnwrap(URL(string: raw), raw)
            XCTAssertFalse(ShellServerPlugin.isAllowedServerURL(url), raw)
        }

        var emptyHTTPS = URLComponents()
        emptyHTTPS.scheme = "https"
        emptyHTTPS.host = ""
        XCTAssertFalse(ShellServerPlugin.isAllowedServerURL(try XCTUnwrap(emptyHTTPS.url)))

        var emptyHTTP = URLComponents()
        emptyHTTP.scheme = "http"
        emptyHTTP.host = ""
        XCTAssertFalse(ShellServerPlugin.isAllowedServerURL(try XCTUnwrap(emptyHTTP.url)))
    }

    func testShellServerPluginExposesScanQrCodeMethod() {
        let plugin = ShellServerPlugin()
        let method = plugin.pluginMethods.first { $0.name == "scanQrCode" }
        XCTAssertNotNil(method)
        XCTAssertEqual(method?.returnType, CAPPluginReturnPromise)
    }

    func testShellServerQrCameraReadinessMapping() {
        XCTAssertEqual(
            ShellServerPlugin.qrCameraReadiness(hasCamera: false, authorizationStatus: .authorized),
            .unavailable
        )
        XCTAssertEqual(
            ShellServerPlugin.qrCameraReadiness(hasCamera: false, authorizationStatus: .notDetermined),
            .unavailable
        )
        XCTAssertEqual(
            ShellServerPlugin.qrCameraReadiness(hasCamera: true, authorizationStatus: .authorized),
            .ready
        )
        XCTAssertEqual(
            ShellServerPlugin.qrCameraReadiness(hasCamera: true, authorizationStatus: .notDetermined),
            .requestPermission
        )
        XCTAssertEqual(
            ShellServerPlugin.qrCameraReadiness(hasCamera: true, authorizationStatus: .denied),
            .permissionDenied
        )
        XCTAssertEqual(
            ShellServerPlugin.qrCameraReadiness(hasCamera: true, authorizationStatus: .restricted),
            .permissionDenied
        )
    }

    func testShellServerQrScanResponsePayloads() {
        let link = "musichoarder://pair?url=https%3A%2F%2Fmusic.example.com&token=tok-123"
        let scanned = ShellServerPlugin.qrScanResponse(for: .scanned(link))
        XCTAssertEqual(scanned["value"] as? String, link)
        XCTAssertNil(scanned["cancelled"])

        let cancelled = ShellServerPlugin.qrScanResponse(for: .cancelled)
        XCTAssertEqual(cancelled["cancelled"] as? Bool, true)
        XCTAssertEqual(cancelled["action"] as? String, "close")

        let paste = ShellServerPlugin.qrScanResponse(for: .pasteLink)
        XCTAssertEqual(paste["cancelled"] as? Bool, true)
        XCTAssertEqual(paste["action"] as? String, "paste")
    }

    private final class MockQrCaptureController: QrCaptureControlling {
        var onPayload: ((String) -> Void)?
        var onFailure: (() -> Void)?
        private(set) var attachedPreview = false
        private(set) var startCalls = 0
        private(set) var stopCalls = 0

        func attachPreview(to view: UIView) {
            attachedPreview = true
        }

        func updatePreviewLayout(in bounds: CGRect, interfaceOrientation: UIInterfaceOrientation?) {}

        func startRunning() {
            startCalls += 1
        }

        func stopRunning() {
            stopCalls += 1
        }
    }

    func testQrScannerViewControllerDeliversSingleScannedPayloadAndStopsCapture() {
        let capture = MockQrCaptureController()
        var outcomes: [QrScanOutcome] = []
        let controller = QrScannerViewController(capture: capture) { outcome in
            outcomes.append(outcome)
        }
        controller.loadViewIfNeeded()

        XCTAssertTrue(capture.attachedPreview)
        XCTAssertEqual(controller.titleLabel.text, "Pair Device")
        XCTAssertEqual(controller.closeButton.title(for: .normal), "Close")
        XCTAssertEqual(controller.pasteLinkButton.configuration?.title, "Paste pairing link instead")

        // Empty/whitespace payloads are ignored.
        controller.handleDetectedPayload("   \n ")
        XCTAssertTrue(outcomes.isEmpty)

        // First valid payload stops capture and delivers once; duplicate detections are ignored.
        let payload = "musichoarder://pair?url=https%3A%2F%2Fmusic.example.com&token=abc"
        controller.handleDetectedPayload("  \(payload)  ")
        controller.handleDetectedPayload("musichoarder://pair?url=https%3A%2F%2Fother.example.com&token=xyz")
        controller.handleCloseTapped()

        XCTAssertEqual(outcomes, [.scanned(payload)])
        XCTAssertGreaterThanOrEqual(capture.stopCalls, 1)
    }

    func testQrScannerViewControllerClosePasteAndBackgroundStopCapture() {
        let closeCapture = MockQrCaptureController()
        var closeOutcomes: [QrScanOutcome] = []
        let closeController = QrScannerViewController(capture: closeCapture) { outcome in
            closeOutcomes.append(outcome)
        }
        closeController.loadViewIfNeeded()
        closeController.handleBackgrounded()
        XCTAssertEqual(closeCapture.stopCalls, 1)

        closeController.handleCloseTapped()
        XCTAssertEqual(closeOutcomes, [.cancelled])
        XCTAssertEqual(closeCapture.stopCalls, 2)

        let pasteCapture = MockQrCaptureController()
        var pasteOutcomes: [QrScanOutcome] = []
        let pasteController = QrScannerViewController(capture: pasteCapture) { outcome in
            pasteOutcomes.append(outcome)
        }
        pasteController.loadViewIfNeeded()
        pasteController.handlePasteLinkTapped()
        XCTAssertEqual(pasteOutcomes, [.pasteLink])
        XCTAssertEqual(pasteCapture.stopCalls, 1)
    }

    // MARK: - Crossfade & Gapless Transitions

    func testAudioEngineEffectiveCrossfadeSeconds() {
        func seconds(
            crossfadeSeconds: Double = 6,
            preserveAlbumGapless: Bool = true,
            repeatMode: String = "off",
            currentAlbum: String = "Album A",
            nextAlbum: String = "Album B",
            currentDuration: Double = 180,
            nextDuration: Double = 180
        ) -> Double {
            AudioEngine.effectiveCrossfadeSeconds(
                crossfadeSeconds: crossfadeSeconds,
                preserveAlbumGapless: preserveAlbumGapless,
                repeatMode: repeatMode,
                currentAlbum: currentAlbum,
                nextAlbum: nextAlbum,
                currentDuration: currentDuration,
                nextDuration: nextDuration
            )
        }

        XCTAssertEqual(seconds(crossfadeSeconds: 0), 0)
        XCTAssertEqual(seconds(), 6)
        XCTAssertEqual(seconds(crossfadeSeconds: 20), 12)
        XCTAssertEqual(seconds(repeatMode: "one"), 0)
        XCTAssertEqual(seconds(currentAlbum: "Live Album", nextAlbum: " live album "), 0)
        XCTAssertEqual(
            seconds(preserveAlbumGapless: false, currentAlbum: "Live Album", nextAlbum: "Live Album"),
            6
        )
        XCTAssertEqual(seconds(currentDuration: 11.5), 0)
    }

    func testAudioEngineEqualPowerGains() {
        let start = AudioEngine.equalPowerGains(progress: 0)
        XCTAssertEqual(start.outgoing, 1, accuracy: 0.0001)
        XCTAssertEqual(start.incoming, 0, accuracy: 0.0001)

        let mid = AudioEngine.equalPowerGains(progress: 0.5)
        XCTAssertEqual(Double(mid.outgoing), sqrt(0.5), accuracy: 0.0001)
        XCTAssertEqual(Double(mid.incoming), sqrt(0.5), accuracy: 0.0001)
        XCTAssertEqual(mid.outgoing * mid.outgoing + mid.incoming * mid.incoming, 1, accuracy: 0.0001)

        let end = AudioEngine.equalPowerGains(progress: 1)
        XCTAssertEqual(end.outgoing, 0, accuracy: 0.0001)
        XCTAssertEqual(end.incoming, 1, accuracy: 0.0001)
    }

    // MARK: - EqualizerDSP & EqualizerProcessor

    func testEqualizerClampsBandsAndComputesHeadroom() {
        let snapshot = EqualizerDSP.makeSnapshot(
            version: 1,
            enabled: true,
            bands: [20, -25, 3.26, Float.nan, 6, 0, 0, 0, 0, 0]
        )
        XCTAssertEqual(snapshot.gain(at: 0), 12)
        XCTAssertEqual(snapshot.gain(at: 1), -12)
        XCTAssertEqual(snapshot.gain(at: 2), 3.5)
        XCTAssertEqual(snapshot.gain(at: 3), 0)
        XCTAssertEqual(snapshot.gain(at: 4), 6)
        XCTAssertTrue(snapshot.hasActiveBands)
        XCTAssertEqual(snapshot.headroomLinear, powf(10.0, -12.0 / 20.0), accuracy: 0.0001)

        let disabled = EqualizerDSP.makeSnapshot(version: 2, enabled: false, bands: [6, 6, 0, 0, 0, 0, 0, 0, 0, 0])
        XCTAssertEqual(disabled.headroomLinear, 1.0, accuracy: 0.0001)
    }

    func testEqualizerBiquadCoefficientsAndUnityBypass() {
        XCTAssertEqual(
            EqualizerDSP.computeCoefficients(type: .peaking, frequency: 1000, sampleRate: 48000, gainDb: 0),
            .unity
        )
        let peak = EqualizerDSP.computeCoefficients(type: .peaking, frequency: 1000, sampleRate: 48000, gainDb: 6)
        let w = (2.0 * Double.pi * 1000.0) / 48000.0
        let numRe = peak.b0 + peak.b1 * cos(w) + peak.b2 * cos(2 * w)
        let numIm = -(peak.b1 * sin(w) + peak.b2 * sin(2 * w))
        let denRe = 1.0 + peak.a1 * cos(w) + peak.a2 * cos(2 * w)
        let denIm = -(peak.a1 * sin(w) + peak.a2 * sin(2 * w))
        let mag = hypot(numRe, numIm) / hypot(denRe, denIm)
        XCTAssertEqual(mag, pow(10.0, 6.0 / 20.0), accuracy: 0.001)
    }

    func testEqualizerProcessorBypassAndClippingSafety() {
        let processor = EqualizerProcessor(sampleRate: 48000, channels: 1)
        processor.prepare(sampleRate: 48000, channels: 1)

        // Disabled EQ with unity ReplayGain must leave samples untouched
        let disabledSnap = EqualizerDSP.makeSnapshot(version: 1, enabled: false, bands: [12, 12, 0, 0, 0, 0, 0, 0, 0, 0])
        processor.syncSnapshot(disabledSnap)
        var samples: [Float] = [0.25, -0.5, 0.75, -0.125]
        let original = samples
        samples.withUnsafeMutableBufferPointer { buf in
            processor.process(
                samples: buf.baseAddress!,
                sampleCount: buf.count,
                channelsInBuffer: 1,
                channelOffset: 0,
                replayGain: 1.0
            )
        }
        XCTAssertEqual(samples, original)

        // Enabled EQ with +12 dB boost and +6 dB ReplayGain must stay clamped within [-1, 1]
        let boostedSnap = EqualizerDSP.makeSnapshot(version: 2, enabled: true, bands: [0, 0, 0, 0, 0, 12, 0, 0, 0, 0])
        processor.syncSnapshot(boostedSnap)
        var sine = (0..<512).map { i in Float(sin(2.0 * Double.pi * 1000.0 * Double(i) / 48000.0)) }
        sine.withUnsafeMutableBufferPointer { buf in
            processor.process(
                samples: buf.baseAddress!,
                sampleCount: buf.count,
                channelsInBuffer: 1,
                channelOffset: 0,
                replayGain: 2.0
            )
        }
        for sample in sine {
            XCTAssertGreaterThanOrEqual(sample, -1.0)
            XCTAssertLessThanOrEqual(sample, 1.0)
            XCTAssertTrue(sample.isFinite)
        }
    }
}

