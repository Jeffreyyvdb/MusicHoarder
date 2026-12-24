import XCTest
@testable import OfflineMusic

final class OfflineMusicTests: XCTestCase {
    private var parent: URL!

    override func setUpWithError() throws {
        parent = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: parent, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try FileManager.default.removeItem(at: parent)
    }

    private func url(_ id: Int) -> String { "https://music.example.com/songs/\(id)/stream" }

    private func song(_ id: Int, url: String? = nil, ext: String = "flac", art: String? = nil) -> DownloadSong {
        DownloadSong(id: id, url: url ?? self.url(id), title: "Song \(id)", artist: "Artist",
                     album: "Album", artwork: art, duration: 200, fileExtension: ext)
    }

    private func album(_ id: String) -> DownloadCollection {
        DownloadCollection(id: id, title: id, subtitle: "", artwork: nil, songIds: [])
    }

    private func store(
        _ owner: String = "server|me",
        manifestWriter: @escaping DownloadStore.ManifestWriter = DownloadStore.defaultManifestWriter
    ) -> DownloadStore {
        DownloadStore(parent: parent, owner: owner, manifestWriter: manifestWriter)
    }

    /// A finished transfer: a file somewhere temporary, handed to the store.
    private func deliver(_ id: Int, to store: DownloadStore, from address: String? = nil) throws {
        let temporary = parent.appendingPathComponent(UUID().uuidString)
        try Data("audio \(id)".utf8).write(to: temporary)
        try store.take(temporary, song: id, from: address ?? url(id))
    }

    func testSnapshotSurvivesRemovingDownloadsButNotSignOutOrLateWrites() throws {
        let owner = "https://music.example.com|one"
        let server = URL(string: "https://music.example.com")
        let first = store(owner)
        XCTAssertFalse(first.hasOfflineLibrary)
        try first.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: first)
        try first.saveOfflineLibrary("{}")
        try first.saveOfflineLibrary(#"{"songs":["夜"]}"#)
        try first.removeAll()

        let next = store(owner)
        XCTAssertFalse(next.snapshot().hasReadySongs)
        XCTAssertTrue(next.hasOfflineLibrary)
        XCTAssertEqual(next.offlineLibrary(), #"{"songs":["夜"]}"#)
        XCTAssertTrue(next.allowsOfflineAccess(owner: owner, serverURL: server))
        XCTAssertFalse(next.allowsOfflineAccess(owner: owner, serverURL: URL(string: "https://other.example.com")))
        XCTAssertFalse(next.allowsOfflineAccess(owner: "https://music.example.com|two", serverURL: server))
        XCTAssertNil(store("https://music.example.com|two").offlineLibrary())
        try next.clearOfflineLibrary()
        XCTAssertFalse(next.hasOfflineLibrary)
        XCTAssertFalse(next.allowsOfflineAccess(owner: owner, serverURL: server))
        XCTAssertThrowsError(try next.saveOfflineLibrary("{}"))
        XCTAssertNil(store(owner).offlineLibrary())
    }

    func testOfflineMediaUsesTheSignedInServersRoutes() {
        let owner = "https://music.example.com:8443|one"
        let paths: [OfflineMediaJob.Kind: String] = [
            .lyrics: "/api/mh/api/tracks/1/lyrics",
            .video: "/api/mh/songs/1/video",
            .stream: "/api/mh/songs/1/video/stream"
        ]
        for (kind, path) in paths {
            let job = OfflineMediaJob(id: 1, kind: kind)
            XCTAssertEqual(job.url(for: owner)?.absoluteString, "https://music.example.com:8443" + path)
            XCTAssertNil(job.url(for: "invalid"))
        }
    }

    @discardableResult
    private func deliverMedia(
        _ kind: OfflineMediaJob.Kind, _ body: String, to store: DownloadStore, mime: String = "application/json"
    ) throws -> Bool {
        let temporary = parent.appendingPathComponent(UUID().uuidString)
        try Data(body.utf8).write(to: temporary)
        return try store.takeMedia(temporary, job: OfflineMediaJob(id: 1, kind: kind), mimeType: mime)
    }

    func testMediaFollowsReadySongsAndEachPreferenceIndependently() throws {
        let first = store()
        try first.keep(album("a"), songs: [song(1), song(2)], appending: false)
        XCTAssertTrue(try first.syncOfflineMedia(lyrics: true, videos: true).isEmpty)
        try deliver(1, to: first)
        let lyrics = #"{"id":1, "plain":"Some words"}"#
        let video = #"{"status":"Ready","fileMissing":false,"syncOffsetMs":450}"#
        let jobs = try first.syncOfflineMedia(lyrics: true, videos: true)
        XCTAssertEqual(Set(jobs), [OfflineMediaJob(id: 1, kind: .lyrics), OfflineMediaJob(id: 1, kind: .video)])
        try deliverMedia(.lyrics, lyrics, to: first)
        try deliverMedia(.video, video, to: first)
        XCTAssertNil(first.offlineMedia(song: 1)?.video)

        let next = store()
        XCTAssertEqual(try next.syncOfflineMedia(lyrics: true, videos: true), [OfflineMediaJob(id: 1, kind: .stream)])
        try deliverMedia(.stream, "movie", to: next, mime: "video/mp4")
        XCTAssertTrue(try next.syncOfflineMedia(lyrics: true, videos: true).isEmpty)
        XCTAssertNil(store("server|other").offlineMedia(song: 1))
        let media = try XCTUnwrap(next.offlineMedia(song: 1))
        XCTAssertEqual(media.lyrics, lyrics)
        XCTAssertEqual(media.video?.json, video)
        let movie = try XCTUnwrap(media.video?.file)
        XCTAssertEqual(try Data(contentsOf: movie), Data("movie".utf8))
        XCTAssertTrue(try next.syncOfflineMedia(lyrics: false, videos: true).isEmpty)
        XCTAssertNil(next.offlineMedia(song: 1)?.lyrics)
        XCTAssertNotNil(next.offlineMedia(song: 1)?.video)
        XCTAssertTrue(try next.syncOfflineMedia(lyrics: false, videos: false).isEmpty)
        XCTAssertFalse(FileManager.default.fileExists(atPath: movie.path))
        XCTAssertEqual(try store().syncOfflineMedia(lyrics: true, videos: true), jobs)
    }

    func testMissingVideoAndSongRemovalLeaveNoPlayableMedia() throws {
        let first = store()
        try first.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: first)
        XCTAssertFalse(try deliverMedia(.video, #"{"status":"Pending","fileMissing":false}"#, to: first))
        XCTAssertFalse(try deliverMedia(.video, #"{"status":"Ready","fileMissing":true}"#, to: first))
        XCTAssertFalse(try deliverMedia(.lyrics, "<html>", to: first, mime: "text/html"))
        try deliverMedia(.video, #"{"status":"Ready","fileMissing":false}"#, to: first)
        try deliverMedia(.stream, "movie", to: first, mime: "video/mp4")
        let movie = try XCTUnwrap(first.offlineMedia(song: 1)?.video?.file)
        try FileManager.default.removeItem(at: movie)
        XCTAssertNil(first.offlineMedia(song: 1)?.video)
        try deliverMedia(.stream, "movie", to: first, mime: "video/mp4")
        try first.remove(song: 1)
        XCTAssertFalse(FileManager.default.fileExists(atPath: movie.path))
        XCTAssertFalse(try deliverMedia(.lyrics, #"{"id":1}"#, to: first))
        try first.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: first)
        XCTAssertEqual(try first.syncOfflineMedia(lyrics: false, videos: true), [OfflineMediaJob(id: 1, kind: .video)])
    }

    func testSignOutCancelsMediaAccessBeforeAudioRemoval() throws {
        let first = store()
        try first.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: first)
        try deliverMedia(.lyrics, #"{"id":1}"#, to: first)
        try deliverMedia(.video, #"{"status":"Ready","fileMissing":false}"#, to: first)
        XCTAssertNotNil(first.offlineMedia(song: 1)?.lyrics)
        try first.clearOfflineLibrary()
        XCTAssertNil(first.offlineMedia(song: 1))
        XCTAssertFalse(try deliverMedia(.stream, "movie", to: first, mime: "video/mp4"))
        XCTAssertFalse(try deliverMedia(.lyrics, #"{"id":1}"#, to: first))
        XCTAssertTrue(try first.syncOfflineMedia(lyrics: true, videos: true).isEmpty)
        let reopened = store()
        XCTAssertNotNil(reopened.localAudio(for: url(1)))
        XCTAssertNil(reopened.offlineMedia(song: 1)?.lyrics)
        XCTAssertEqual(try reopened.syncOfflineMedia(lyrics: false, videos: true), [OfflineMediaJob(id: 1, kind: .video)])
    }

    func testADownloadedSongIsFoundByItsStreamAddressAfterARestart() throws {
        let first = store()
        try first.keep(album("a"), songs: [song(1), song(2)], appending: false)
        try deliver(1, to: first)

        let next = store()
        let file = try XCTUnwrap(next.localAudio(for: url(1)))
        XCTAssertEqual(try String(contentsOf: file, encoding: .utf8), "audio 1")
        XCTAssertEqual(file.pathExtension, "flac")
        XCTAssertNil(next.localAudio(for: url(2)))
        XCTAssertEqual(next.manifest.waiting.map(\.id), [2])
        XCTAssertEqual(next.manifest.readyBytes, 7)
    }

    func testASongTwoCollectionsShareStaysUntilBothAreGone() throws {
        let store = store()
        try store.keep(album("a"), songs: [song(1), song(2)], appending: false)
        try store.keep(album("p"), songs: [song(2)], appending: false)
        try deliver(1, to: store)
        try deliver(2, to: store)
        let first = try XCTUnwrap(store.localAudio(for: url(1)))

        try store.remove(collection: "a")
        XCTAssertFalse(FileManager.default.fileExists(atPath: first.path))
        XCTAssertNotNil(store.localAudio(for: url(2)))

        try store.remove(collection: "p")
        XCTAssertNil(store.localAudio(for: url(2)))
        XCTAssertTrue(store.manifest.songs.isEmpty)
    }

    func testAskingAgainBringsAChangedPlaylistUpToDateAndKeepsWhatIsHere() throws {
        let store = store()
        try store.keep(album("p"), songs: [song(1), song(2)], appending: false)
        try deliver(1, to: store)
        try store.failed(song: 2, from: url(2), because: .server)
        XCTAssertEqual(store.manifest.songs[2]?.failure, .server)

        try store.keep(album("p"), songs: [song(3), song(2), song(1)], appending: false)
        XCTAssertNotNil(store.localAudio(for: url(1)))
        XCTAssertEqual(store.manifest.waiting.map(\.id), [2, 3])
        XCTAssertEqual(store.manifest.collections.map(\.songIds), [[3, 2, 1]])

        try store.keep(album("p"), songs: [song(3)], appending: false)
        XCTAssertNil(store.localAudio(for: url(1)))
    }

    func testPickedSongsAddUpInOneCollection() throws {
        let store = store()
        try store.keep(album("songs"), songs: [song(1)], appending: true)
        try store.keep(album("songs"), songs: [song(2)], appending: true)
        try store.keep(album("songs"), songs: [song(1)], appending: true)
        XCTAssertEqual(store.manifest.collections.map(\.songIds), [[1, 2]])

        try store.remove(song: 1)
        try store.remove(song: 2)
        XCTAssertTrue(store.manifest.collections.isEmpty)
    }

    func testATransferForASongNoLongerWantedLeavesNothing() throws {
        let store = store()
        try store.keep(album("a"), songs: [song(1)], appending: false)
        try store.remove(collection: "a")
        try deliver(1, to: store)
        XCTAssertNil(store.localAudio(for: url(1)))
        XCTAssertTrue(store.manifest.songs.isEmpty)
    }

    func testASongFromANewAddressReplacesTheOldFile() throws {
        let store = store()
        try store.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: store)
        let converted = url(1) + "?format=wav"
        try store.keep(album("a"), songs: [song(1, url: converted, ext: "wav")], appending: false)
        XCTAssertNil(store.localAudio(for: url(1)))
        try deliver(1, to: store) // the old transfer, late
        XCTAssertEqual(store.manifest.songs[1]?.state, .waiting)
        try deliver(1, to: store, from: converted)
        XCTAssertEqual(store.localAudio(for: converted)?.pathExtension, "wav")
    }

    func testAMissingFileIsFetchedAgain() throws {
        let first = store()
        try first.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: first)
        try FileManager.default.removeItem(at: try XCTUnwrap(first.localAudio(for: url(1))))
        XCTAssertEqual(store().manifest.waiting.map(\.id), [1])
    }

    func testAccountsDoNotSeeEachOthersSongs() throws {
        let mine = store("server|me")
        try mine.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: mine)
        let theirs = store("server|them")
        XCTAssertNil(theirs.localAudio(for: url(1)))
        try theirs.removeAll()
        XCTAssertNotNil(store("server|me").localAudio(for: url(1)))
    }

    func testACoverStaysWhileSomethingNamesIt() throws {
        let cover = "https://music.example.com/cover/1"
        let store = store()
        try store.keep(album("a"), songs: [song(1, art: cover)], appending: false)
        XCTAssertEqual(store.missingArt(), [cover])
        let temporary = parent.appendingPathComponent("cover")
        try Data("image".utf8).write(to: temporary)
        try store.takeArt(temporary, cover: cover)
        XCTAssertNotNil(store.localArt(for: cover))
        XCTAssertTrue(store.missingArt().isEmpty)
        try store.remove(collection: "a")
        XCTAssertNil(store.localArt(for: cover))
    }

    func testAnExtensionFromThePageCannotLeaveTheFolder() {
        XCTAssertEqual(song(1, ext: "FLAC").fileName, "1.flac")
        XCTAssertEqual(song(1, ext: "/../x").fileName, "1.mp3")
        XCTAssertEqual(song(1, ext: "").fileName, "1.mp3")
    }

    func testArtworkCacheConsistencyAcrossTakeArtDiscardRemoveAllAndRestart() throws {
        let sharedCover = "https://music.example.com/cover/shared"
        let uniqueCover = "https://music.example.com/cover/unique"
        let first = store()
        try first.keep(album("a"), songs: [song(1, art: uniqueCover), song(2, art: sharedCover)], appending: false)
        try first.keep(album("b"), songs: [song(3, art: sharedCover)], appending: false)
        XCTAssertEqual(first.missingArt(), [sharedCover, uniqueCover])

        for (name, cover) in [("shared", sharedCover), ("unique", uniqueCover)] {
            let tmp = parent.appendingPathComponent("cover-\(name)")
            try Data("img-\(name)".utf8).write(to: tmp)
            try first.takeArt(tmp, cover: cover)
        }
        XCTAssertTrue(first.missingArt().isEmpty)
        let uniqueFile = try XCTUnwrap(first.localArt(for: uniqueCover))
        XCTAssertNotNil(first.localArt(for: sharedCover))
        XCTAssertEqual(Set(first.snapshot().artByCoverURL.keys), [sharedCover, uniqueCover])

        // Removing collection "a" discards uniqueCover from disk and the in-memory index,
        // while keeping sharedCover referenced by collection "b".
        try first.remove(collection: "a")
        XCTAssertFalse(FileManager.default.fileExists(atPath: uniqueFile.path))
        XCTAssertNil(first.localArt(for: uniqueCover))
        XCTAssertNotNil(first.localArt(for: sharedCover))
        XCTAssertEqual(Set(first.snapshot().artByCoverURL.keys), [sharedCover])

        // Restarting repopulates the artwork index from disk once at init.
        let reloaded = store()
        XCTAssertNotNil(reloaded.localArt(for: sharedCover))
        XCTAssertNil(reloaded.localArt(for: uniqueCover))
        XCTAssertTrue(reloaded.missingArt().isEmpty)

        // removeAll clears the in-memory index as well as disk.
        try reloaded.removeAll()
        XCTAssertNil(reloaded.localArt(for: sharedCover))
        XCTAssertTrue(reloaded.snapshot().artByCoverURL.isEmpty)
    }

    func testSnapshotReflectsReadySongsArtBytesAndWifiFlag() throws {
        XCTAssertNil(DownloadSnapshot.empty.owner)
        XCTAssertFalse(DownloadSnapshot.empty.hasReadySongs)
        XCTAssertTrue(DownloadSnapshot.empty.readyAudioByURL.isEmpty)
        XCTAssertTrue(DownloadSnapshot.empty.artByCoverURL.isEmpty)

        let cover = "https://music.example.com/cover/album-1"
        let collection = DownloadCollection(id: "a", title: "Album A", subtitle: "Artist", artwork: cover, songIds: [])
        let store = store()
        try store.keep(collection, songs: [song(1, art: cover), song(2, art: cover)], appending: false)
        try deliver(1, to: store)
        let tmpCover = parent.appendingPathComponent("cover-a")
        try Data("webp".utf8).write(to: tmpCover)
        try store.takeArt(tmpCover, cover: cover)

        let snap = store.snapshot(waitsForWifi: true)
        XCTAssertEqual(snap.owner, "server|me")
        XCTAssertTrue(snap.hasReadySongs)
        XCTAssertEqual(snap.songs.count, 2)
        XCTAssertEqual(snap.collections.count, 1)
        XCTAssertEqual(snap.readyBytes, 7)
        XCTAssertTrue(snap.waitsForWifi)
        XCTAssertEqual(snap.readyAudioByURL[url(1)], store.localAudio(for: url(1)))
        XCTAssertNil(snap.readyAudioByURL[url(2)])
        XCTAssertEqual(snap.artByCoverURL[cover], store.localArt(for: cover))

        try store.remove(collection: "a")
        let cleared = store.snapshot(waitsForWifi: false)
        XCTAssertFalse(cleared.hasReadySongs)
        XCTAssertTrue(cleared.readyAudioByURL.isEmpty)
        XCTAssertTrue(cleared.artByCoverURL.isEmpty)
        XCTAssertEqual(cleared.readyBytes, 0)
        XCTAssertFalse(cleared.waitsForWifi)
    }

    func testDownloadJobStrictWeakOrderingAndRoundTrip() {
        let jobs: [DownloadJob] = [
            .song(owner: "b", id: 2, url: url(2)),
            .art(owner: "b", cover: "https://music.example.com/c/2"),
            .song(owner: "a", id: 10, url: url(10)),
            .art(owner: "a", cover: "https://music.example.com/c/2"),
            .art(owner: "a", cover: "https://music.example.com/c/1"),
            .song(owner: "a", id: 2, url: url(2)),
            .song(owner: "a", id: 2, url: url(2) + "?alt=1")
        ]

        // Round-trip Codable taskDescription
        for job in jobs {
            XCTAssertEqual(DownloadJob(taskDescription: job.taskDescription), job)
        }

        // Strict weak ordering axioms: irreflexivity, asymmetry, transitivity
        for a in jobs {
            XCTAssertFalse(DownloadJob.isOrderedBefore(a, a))
            for b in jobs {
                if DownloadJob.isOrderedBefore(a, b) {
                    XCTAssertFalse(DownloadJob.isOrderedBefore(b, a))
                    for c in jobs where DownloadJob.isOrderedBefore(b, c) {
                        XCTAssertTrue(DownloadJob.isOrderedBefore(a, c))
                    }
                }
            }
        }

        // Art strictly precedes songs, with deterministic tie-breaking
        let sorted = jobs.sorted(by: DownloadJob.isOrderedBefore)
        let firstSongIndex = sorted.firstIndex {
            if case .song = $0 { return true }
            return false
        }
        XCTAssertEqual(firstSongIndex, 3)
        XCTAssertEqual(sorted[0], .art(owner: "a", cover: "https://music.example.com/c/1"))
        XCTAssertEqual(sorted[1], .art(owner: "a", cover: "https://music.example.com/c/2"))
        XCTAssertEqual(sorted[2], .art(owner: "b", cover: "https://music.example.com/c/2"))
        XCTAssertEqual(sorted[3], .song(owner: "a", id: 2, url: url(2)))
        XCTAssertEqual(sorted[4], .song(owner: "a", id: 2, url: url(2) + "?alt=1"))
        XCTAssertEqual(sorted[5], .song(owner: "a", id: 10, url: url(10)))
        XCTAssertEqual(sorted[6], .song(owner: "b", id: 2, url: url(2)))
    }

    func testDownloadSchedulerBoundsConcurrencyAndRefillsSlots() {
        var wanted: Set<DownloadJob> = []
        for i in 1...500 {
            wanted.insert(.song(owner: "me", id: i, url: url(i)))
        }
        for i in 1...50 {
            wanted.insert(.art(owner: "me", cover: String(format: "https://music.example.com/cover/%03d", i)))
        }

        var scheduler = DownloadScheduler(maxConcurrent: 6)
        scheduler.reconcile(wanted: wanted, active: [])

        let initial = scheduler.takeNextBatch()
        XCTAssertEqual(initial.count, 6)
        XCTAssertEqual(scheduler.active.count, 6)
        XCTAssertTrue(scheduler.takeNextBatch().isEmpty)

        var dispatched = initial
        var peakActive = scheduler.active.count
        var inFlight = initial
        while !inFlight.isEmpty {
            let finished = inFlight.removeFirst()
            scheduler.complete(finished)
            let next = scheduler.takeNextBatch()
            inFlight.append(contentsOf: next)
            dispatched.append(contentsOf: next)
            peakActive = max(peakActive, scheduler.active.count)
        }

        XCTAssertEqual(peakActive, 6)
        XCTAssertEqual(dispatched.count, 550)
        XCTAssertTrue(scheduler.active.isEmpty)
        XCTAssertTrue(scheduler.pending.isEmpty)
        // All 50 artwork jobs must be dispatched before the first song job.
        for job in dispatched.prefix(50) {
            if case .song = job { XCTFail("Expected artwork before songs, got \(job)") }
        }
        for job in dispatched.dropFirst(50) {
            if case .art = job { XCTFail("Expected songs after artwork, got \(job)") }
        }

        // Pruning drops unwanted pending and active jobs.
        let kept = Set(wanted.prefix(10))
        scheduler.reconcile(wanted: wanted, active: [])
        _ = scheduler.takeNextBatch()
        scheduler.prune(wanted: kept)
        XCTAssertTrue(scheduler.active.isSubset(of: kept))
        XCTAssertTrue(scheduler.pending.allSatisfy { kept.contains($0) })
    }

    func testSnapshotOf500SongsFindsItsArtworkWithoutReadingTheDisk() throws {
        let store = store()
        let covers = (1...25).map { "https://music.example.com/cover/\($0)" }
        let songs = (1...500).map { id in
            song(id, art: covers[(id - 1) % covers.count])
        }
        let playlist = DownloadCollection(
            id: "big-playlist", title: "Big Playlist", subtitle: "500 tracks",
            artwork: covers[0], songIds: songs.map(\.id)
        )
        try store.keep(playlist, songs: songs, appending: false)
        for (index, cover) in covers.enumerated() {
            let tmp = parent.appendingPathComponent("cover-\(index)")
            try Data("img".utf8).write(to: tmp)
            try store.takeArt(tmp, cover: cover)
        }

        // With the files gone, only the store's own index can still name them. A time limit would
        // measure the CI machine instead.
        try FileManager.default.removeItem(at: store.artFile(covers[0]).deletingLastPathComponent())
        let snapshot = store.snapshot()

        XCTAssertEqual(snapshot.songs.count, 500)
        XCTAssertEqual(snapshot.artByCoverURL.count, 25)
        XCTAssertTrue(store.missingArt().isEmpty)
    }

    func testAuthFailuresResetSelectivelyAndRetryFailedResetsAllFailures() throws {
        let first = store()
        try first.keep(album("a"), songs: [song(1), song(2), song(3)], appending: false)
        try deliver(1, to: first)
        try first.failed(song: 2, from: url(2), because: .auth)
        try first.failed(song: 3, from: url(3), because: .space)

        XCTAssertEqual(first.manifest.songs[2]?.state, .failed)
        XCTAssertEqual(first.manifest.songs[2]?.failure, .auth)
        XCTAssertEqual(first.manifest.songs[3]?.failure, .space)

        // Selective retry (used on open(owner:)) resets only .auth failures.
        XCTAssertEqual(try first.retryFailed(only: .auth), 1)
        let afterAuthRetry = store()
        XCTAssertEqual(afterAuthRetry.manifest.songs[1]?.state, .ready)
        XCTAssertEqual(afterAuthRetry.manifest.songs[2]?.state, .waiting)
        XCTAssertNil(afterAuthRetry.manifest.songs[2]?.failure)
        XCTAssertEqual(afterAuthRetry.manifest.songs[3]?.state, .failed)
        XCTAssertEqual(afterAuthRetry.manifest.songs[3]?.failure, .space)

        // Full retryFailed resets remaining failed songs without touching ready ones.
        XCTAssertEqual(try afterAuthRetry.retryFailed(), 1)
        let afterFullRetry = store()
        XCTAssertEqual(afterFullRetry.manifest.songs[1]?.state, .ready)
        XCTAssertEqual(afterFullRetry.manifest.songs[3]?.state, .waiting)
        XCTAssertNil(afterFullRetry.manifest.songs[3]?.failure)
    }

    func testAFailureFromALaterBuildKeepsTheManifestReadable() throws {
        var manifest = DownloadManifest()
        _ = manifest.keep(album("a"), songs: [song(1)], appending: false)
        manifest.failed(song: 1, from: url(1), because: .network)
        let json = String(decoding: try JSONEncoder().encode(manifest), as: UTF8.self)
            .replacingOccurrences(of: "\"network\"", with: "\"from-a-later-build\"")

        let read = try JSONDecoder().decode(DownloadManifest.self, from: Data(json.utf8))
        XCTAssertEqual(read.songs[1]?.state, .failed)
        XCTAssertEqual(read.songs[1]?.failure, .server)
    }

    func testBulkSpaceFailureTransitionsOnlyWaitingSongsAndPersistsAcrossReload() throws {
        let first = store()
        try first.keep(album("a"), songs: [song(1), song(2), song(3), song(4)], appending: false)
        try deliver(1, to: first)
        try first.failed(song: 2, from: url(2), because: .auth)

        let transitioned = try first.failAllWaiting(because: .space)
        XCTAssertEqual(transitioned, 2)
        XCTAssertTrue(first.manifest.waiting.isEmpty)

        let reloaded = store()
        XCTAssertEqual(reloaded.manifest.songs[1]?.state, .ready)
        XCTAssertNil(reloaded.manifest.songs[1]?.failure)
        XCTAssertEqual(reloaded.manifest.songs[2]?.state, .failed)
        XCTAssertEqual(reloaded.manifest.songs[2]?.failure, .auth)
        XCTAssertEqual(reloaded.manifest.songs[3]?.state, .failed)
        XCTAssertEqual(reloaded.manifest.songs[3]?.failure, .space)
        XCTAssertEqual(reloaded.manifest.songs[4]?.state, .failed)
        XCTAssertEqual(reloaded.manifest.songs[4]?.failure, .space)
    }

    func testSchedulerBoundsToDefaultMaxConcurrentAndHaltsCleanlyOnSpaceError() throws {
        let first = store()
        let tracks = (1...12).map { song($0) }
        try first.keep(album("a"), songs: tracks, appending: false)

        let wanted = Set(first.manifest.waiting.map { DownloadJob.song(owner: first.owner, id: $0.id, url: $0.url) })
        var scheduler = DownloadScheduler()
        XCTAssertEqual(scheduler.maxConcurrent, DownloadScheduler.defaultMaxConcurrent)
        XCTAssertEqual(scheduler.maxConcurrent, 6)

        scheduler.reconcile(wanted: wanted, active: [])
        let batch = scheduler.takeNextBatch()
        XCTAssertEqual(batch.count, DownloadScheduler.defaultMaxConcurrent)
        XCTAssertEqual(scheduler.active.count, DownloadScheduler.defaultMaxConcurrent)
        XCTAssertEqual(scheduler.pending.count, 6)
        XCTAssertFalse(scheduler.hasPendingToStart)

        // First active task hits a .space error: halt returns all active jobs to cancel, clears
        // pending work, and bulk-fails every remaining waiting song.
        let toCancel = scheduler.halt()
        XCTAssertEqual(toCancel, Set(batch))
        XCTAssertTrue(scheduler.active.isEmpty)
        XCTAssertTrue(scheduler.pending.isEmpty)
        XCTAssertFalse(scheduler.hasPendingToStart)
        XCTAssertTrue(scheduler.takeNextBatch().isEmpty)

        XCTAssertEqual(try first.failAllWaiting(because: .space), 12)
        XCTAssertTrue(first.manifest.waiting.isEmpty)

        // Cancelled tasks finishing afterward must not start any new pending jobs.
        for cancelled in toCancel {
            scheduler.complete(cancelled)
            XCTAssertFalse(scheduler.hasPendingToStart)
            XCTAssertTrue(scheduler.takeNextBatch().isEmpty)
        }
    }

    func testIsOutOfSpaceErrorClassifiesOnlyStorageExhaustionErrors() {
        let cocoaOutOfSpace = NSError(domain: NSCocoaErrorDomain, code: NSFileWriteOutOfSpaceError)
        let posixOutOfSpace = NSError(domain: NSPOSIXErrorDomain, code: Int(ENOSPC))
        let wrappedOutOfSpace = NSError(
            domain: NSCocoaErrorDomain,
            code: NSFileWriteUnknownError,
            userInfo: [NSUnderlyingErrorKey: posixOutOfSpace]
        )
        let permissionDenied = NSError(domain: NSCocoaErrorDomain, code: NSFileWriteNoPermissionError)
        let missingFile = NSError(domain: NSCocoaErrorDomain, code: NSFileNoSuchFileError)

        XCTAssertTrue(DownloadStore.isOutOfSpaceError(cocoaOutOfSpace))
        XCTAssertTrue(DownloadStore.isOutOfSpaceError(posixOutOfSpace))
        XCTAssertTrue(DownloadStore.isOutOfSpaceError(wrappedOutOfSpace))
        XCTAssertFalse(DownloadStore.isOutOfSpaceError(permissionDenied))
        XCTAssertFalse(DownloadStore.isOutOfSpaceError(missingFile))
    }

    func testACompressedSongIsFetchedFromItsSourceAndFoundByItsStreamAddress() throws {
        let source = url(1) + "?format=aac&bitrate=320"
        let small = DownloadSong(id: 1, url: url(1), title: "", artist: "", album: "", artwork: nil,
                                 duration: nil, fileExtension: "m4a", source: source)
        let first = store()
        try first.keep(album("a"), songs: [small], appending: false)
        XCTAssertEqual(first.manifest.waiting.map(\.address), [source])

        try deliver(1, to: first) // an old transfer of the original: not what is wanted now
        XCTAssertNil(first.localAudio(for: url(1)))
        try deliver(1, to: first, from: source)
        XCTAssertEqual(first.localAudio(for: url(1))?.pathExtension, "m4a")
        try first.flushIfNeeded()
        XCTAssertEqual(store().localAudio(for: url(1))?.pathExtension, "m4a")

        // Asked for again in another quality: what is here stays.
        try first.keep(album("a"), songs: [song(1), song(2)], appending: false)
        XCTAssertEqual(first.localAudio(for: url(1))?.pathExtension, "m4a")
        XCTAssertEqual(first.manifest.waiting.map(\.id), [2])
    }

    func testChangingTheQualityAppliesToSongsThatAreNotHereYet() throws {
        let first = store()
        try first.keep(album("a"), songs: [song(1)], appending: false)
        try first.failed(song: 1, from: url(1), because: .network)
        let small = DownloadSong(id: 1, url: url(1), title: "", artist: "", album: "", artwork: nil,
                                 duration: nil, fileExtension: "m4a", source: url(1) + "?format=aac&bitrate=128")
        try first.keep(album("a"), songs: [small], appending: false)
        XCTAssertEqual(first.manifest.waiting.map(\.fileName), ["1.m4a"])
        XCTAssertEqual(first.manifest.waiting.map(\.address), [url(1) + "?format=aac&bitrate=128"])

        // The same from Settings, for whatever failed; the rest is retried as it was.
        try first.keep(album("b"), songs: [song(2), song(3)], appending: false)
        try deliver(3, to: first)
        for song in first.manifest.waiting { try first.failed(song: song.id, from: song.address, because: .network) }
        try first.retryFailed(as: [song(1), DownloadSong(
            id: 3, url: url(3), title: "", artist: "", album: "", artwork: nil, duration: nil,
            fileExtension: "m4a", source: url(3) + "?format=aac&bitrate=128")])
        XCTAssertEqual(first.manifest.waiting.map(\.address), [url(1), url(2)])
        XCTAssertEqual(first.localAudio(for: url(3))?.pathExtension, "flac")
    }

    func testAFileErrorOnlyMeansAFullPhoneWhenThereIsNoRoom() {
        let noSpace = NSError(domain: NSPOSIXErrorDomain, code: Int(ENOSPC))
        let plenty: Int64 = 149_000_000_000
        for error in [URLError(.cannotWriteToFile), URLError(.cannotCreateFile), noSpace] as [Error] {
            XCTAssertTrue(DownloadSpace.isSaveError(error))
            XCTAssertFalse(DownloadSpace.isFull(after: error, freeBytes: plenty))
            XCTAssertTrue(DownloadSpace.isFull(after: error, freeBytes: 1_000_000))
        }
        XCTAssertFalse(DownloadSpace.isSaveError(URLError(.networkConnectionLost)))
        // iOS did not say how much is left.
        XCTAssertTrue(DownloadSpace.isFull(after: noSpace, freeBytes: nil))
        XCTAssertFalse(DownloadSpace.isFull(after: URLError(.cannotWriteToFile), freeBytes: nil))
    }

    func testLeftoversOfFailedTransfersAreRemovedAndNothingElse() throws {
        let folder = parent.appendingPathComponent("com.apple.nsurlsessiond/Downloads/com.example.app")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let leftover = folder.appendingPathComponent("CFNetworkDownload_abc123.tmp")
        let other = folder.appendingPathComponent("notes.txt")
        let outside = parent.appendingPathComponent("CFNetworkDownload_def456.tmp")
        for file in [leftover, other, outside] { try Data("x".utf8).write(to: file) }

        // It may be a finished transfer iOS has yet to hand over.
        XCTAssertEqual(DownloadSpace.removeLeftovers(inCaches: parent, nothingWaiting: false), 0)
        let later = Date().addingTimeInterval(2 * 24 * 60 * 60)
        XCTAssertEqual(DownloadSpace.removeLeftovers(inCaches: parent, nothingWaiting: false, now: later), 1)

        XCTAssertFalse(FileManager.default.fileExists(atPath: leftover.path))
        XCTAssertTrue(FileManager.default.fileExists(atPath: other.path))
        XCTAssertTrue(FileManager.default.fileExists(atPath: outside.path))
        XCTAssertEqual(DownloadSpace.removeLeftovers(inCaches: parent.appendingPathComponent("none"), nothingWaiting: true), 0)
    }

    func testRecentLeftoversGoAtOnceWhenNoSongIsWaiting() throws {
        let caches = parent.appendingPathComponent("caches")
        let folder = caches.appendingPathComponent("com.apple.nsurlsessiond/Downloads/com.example.app")
        let temporary = parent.appendingPathComponent("tmp")
        for place in [folder, temporary] {
            try FileManager.default.createDirectory(at: place, withIntermediateDirectories: true)
            for name in ["CFNetworkDownload_abc123.tmp", "notes.txt"] {
                try Data("x".utf8).write(to: place.appendingPathComponent(name))
            }
        }

        XCTAssertEqual(DownloadSpace.removeLeftovers(inTemporary: temporary, nothingWaiting: false), 0)
        XCTAssertEqual(DownloadSpace.removeLeftovers(inTemporary: temporary, nothingWaiting: true), 1)
        XCTAssertEqual(DownloadSpace.removeLeftovers(inCaches: caches, nothingWaiting: true), 1)
        for place in [folder, temporary] {
            XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: place.path), ["notes.txt"])
        }
    }

    func testRemoveCollectionDeletesFilesBeforeSavingAndFallsBackOnAtomicOutOfSpace() throws {
        let cover = "https://music.example.com/cover/delete-collection"
        var failAtomicWithOutOfSpace = false
        var observedAudioExistedDuringSave: Bool?
        var observedArtExistedDuringSave: Bool?
        var writeAttempts: [Bool] = []
        var audioURLToCheck: URL?
        var artURLToCheck: URL?

        let first = store(manifestWriter: { data, url, atomic in
            writeAttempts.append(atomic)
            if let audioURL = audioURLToCheck {
                observedAudioExistedDuringSave = FileManager.default.fileExists(atPath: audioURL.path)
            }
            if let artURL = artURLToCheck {
                observedArtExistedDuringSave = FileManager.default.fileExists(atPath: artURL.path)
            }
            if failAtomicWithOutOfSpace && atomic {
                throw NSError(domain: NSCocoaErrorDomain, code: NSFileWriteOutOfSpaceError)
            }
            try DownloadStore.defaultManifestWriter(data, url, atomic)
        })

        try first.keep(album("a"), songs: [song(1, art: cover), song(2, art: cover)], appending: false)
        try deliver(1, to: first)
        try deliver(2, to: first)
        let tmpCover = parent.appendingPathComponent("cover-del-col")
        try Data("image-bytes".utf8).write(to: tmpCover)
        try first.takeArt(tmpCover, cover: cover)

        audioURLToCheck = try XCTUnwrap(first.localAudio(for: url(1)))
        artURLToCheck = try XCTUnwrap(first.localArt(for: cover))
        writeAttempts.removeAll()
        failAtomicWithOutOfSpace = true

        try first.remove(collection: "a")

        XCTAssertEqual(observedAudioExistedDuringSave, false)
        XCTAssertEqual(observedArtExistedDuringSave, false)
        XCTAssertEqual(writeAttempts, [true, false])

        // Reloading must not re-queue the deleted songs.
        let reloaded = store()
        XCTAssertTrue(reloaded.manifest.songs.isEmpty)
        XCTAssertTrue(reloaded.manifest.collections.isEmpty)
        XCTAssertTrue(reloaded.manifest.waiting.isEmpty)
    }

    func testRemoveSongDeletesFilesBeforeSavingAndFallsBackOnAtomicOutOfSpace() throws {
        var failAtomicWithENOSPC = false
        var observedAudioExistedDuringSave: Bool?
        var writeAttempts: [Bool] = []
        var audioURLToCheck: URL?

        let first = store(manifestWriter: { data, url, atomic in
            writeAttempts.append(atomic)
            if let audioURL = audioURLToCheck {
                observedAudioExistedDuringSave = FileManager.default.fileExists(atPath: audioURL.path)
            }
            if failAtomicWithENOSPC && atomic {
                throw NSError(domain: NSPOSIXErrorDomain, code: Int(ENOSPC))
            }
            try DownloadStore.defaultManifestWriter(data, url, atomic)
        })

        try first.keep(album("songs"), songs: [song(1), song(2)], appending: false)
        try deliver(1, to: first)
        try deliver(2, to: first)

        audioURLToCheck = try XCTUnwrap(first.localAudio(for: url(1)))
        writeAttempts.removeAll()
        failAtomicWithENOSPC = true

        try first.remove(song: 1)

        XCTAssertEqual(observedAudioExistedDuringSave, false)
        XCTAssertEqual(writeAttempts, [true, false])

        let reloaded = store()
        XCTAssertNil(reloaded.manifest.songs[1])
        XCTAssertEqual(reloaded.manifest.songs[2]?.state, .ready)
        XCTAssertTrue(reloaded.manifest.waiting.isEmpty)
    }

    func testNonAtomicFallbackSkipsWhenManifestGrowsOrErrorIsNotOutOfSpace() throws {
        var simulatedError: NSError?
        var writeAttempts: [Bool] = []

        let first = store(manifestWriter: { data, url, atomic in
            writeAttempts.append(atomic)
            if let error = simulatedError, atomic {
                throw error
            }
            try DownloadStore.defaultManifestWriter(data, url, atomic)
        })

        try first.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: first)

        // Adding songs grows manifest.json beyond existingFileSize -> must NOT fall back to non-atomic.
        writeAttempts.removeAll()
        simulatedError = NSError(domain: NSCocoaErrorDomain, code: NSFileWriteOutOfSpaceError)
        XCTAssertThrowsError(try first.keep(album("b"), songs: [song(2), song(3)], appending: false)) { error in
            XCTAssertTrue(DownloadStore.isOutOfSpaceError(error))
        }
        XCTAssertEqual(writeAttempts, [true])

        // Non-space error even when the manifest shrinks -> must NOT fall back to non-atomic.
        let second = store("server|other", manifestWriter: { data, url, atomic in
            writeAttempts.append(atomic)
            if let error = simulatedError, atomic {
                throw error
            }
            try DownloadStore.defaultManifestWriter(data, url, atomic)
        })
        simulatedError = nil
        try second.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: second)

        writeAttempts.removeAll()
        simulatedError = NSError(domain: NSCocoaErrorDomain, code: NSFileWriteNoPermissionError)
        XCTAssertThrowsError(try second.remove(collection: "a")) { error in
            let nsError = error as NSError
            XCTAssertEqual(nsError.domain, NSCocoaErrorDomain)
            XCTAssertEqual(nsError.code, NSFileWriteNoPermissionError)
        }
        XCTAssertEqual(writeAttempts, [true])
    }

    func testSaveFailurePropagatesToCallersInsteadOfFailingSilently() throws {
        var alwaysFail = false
        let first = store(manifestWriter: { data, url, atomic in
            if alwaysFail {
                throw NSError(domain: NSCocoaErrorDomain, code: NSFileWriteOutOfSpaceError)
            }
            try DownloadStore.defaultManifestWriter(data, url, atomic)
        })

        try first.keep(album("a"), songs: [song(1), song(2)], appending: false)
        try deliver(1, to: first)

        alwaysFail = true

        XCTAssertThrowsError(try first.remove(song: 1)) { error in
            XCTAssertTrue(DownloadStore.isOutOfSpaceError(error))
        }
        XCTAssertThrowsError(try first.remove(collection: "a")) { error in
            XCTAssertTrue(DownloadStore.isOutOfSpaceError(error))
        }
        XCTAssertThrowsError(try first.keep(album("b"), songs: [song(3)], appending: false)) { error in
            XCTAssertTrue(DownloadStore.isOutOfSpaceError(error))
        }
    }

    func testFailedBatchFlushKeepsPendingChangesForRetry() throws {
        var full = false
        let first = store(manifestWriter: { data, url, atomic in
            if full { throw NSError(domain: NSCocoaErrorDomain, code: NSFileWriteOutOfSpaceError) }
            try DownloadStore.defaultManifestWriter(data, url, atomic)
        })
        try first.keep(album("a"), songs: [song(1), song(2)], appending: false)
        try deliver(1, to: first)
        try first.failed(song: 2, from: url(2), because: .auth)

        full = true
        XCTAssertThrowsError(try first.flushIfNeeded()) { error in
            XCTAssertTrue(DownloadStore.isOutOfSpaceError(error))
        }
        XCTAssertTrue(first.isDirty)
        XCTAssertEqual(first.manifestWriteCount, 1)

        full = false
        XCTAssertTrue(try first.flushIfNeeded())
        XCTAssertFalse(first.isDirty)
        XCTAssertEqual(first.manifestWriteCount, 2)
        let reloaded = store()
        XCTAssertEqual(reloaded.manifest.songs[1]?.state, .ready)
        XCTAssertEqual(reloaded.manifest.songs[2]?.failure, .auth)
    }

    func testCoalescedFlushReducesDiskWritesFor500SongsAnd25Covers() throws {
        let first = store()
        let covers = (1...25).map { "https://music.example.com/cover/\($0)" }
        let songs = (1...500).map { id in
            song(id, art: covers[(id - 1) % covers.count])
        }
        let playlist = DownloadCollection(
            id: "bulk-500", title: "Bulk 500", subtitle: "500 tracks",
            artwork: covers[0], songIds: songs.map(\.id)
        )
        try first.keep(playlist, songs: songs, appending: false)
        XCTAssertEqual(first.manifestWriteCount, 1)

        for (index, cover) in covers.enumerated() {
            let tmp = parent.appendingPathComponent("cover-\(index)")
            try Data("img-\(index)".utf8).write(to: tmp)
            try first.takeArt(tmp, cover: cover)
        }
        // Delivering artwork never rewrites manifest.json.
        XCTAssertEqual(first.manifestWriteCount, 1)

        for id in 1...499 {
            try deliver(id, to: first)
        }
        XCTAssertTrue(first.isDirty)
        XCTAssertLessThan(first.manifestWriteCount, 25)

        try deliver(500, to: first)
        try first.flushIfNeeded()
        XCTAssertFalse(first.isDirty)
        XCTAssertLessThan(first.manifestWriteCount, 25)

        // Verify manifest.json itself persists all 500 ready songs (not just disk reconciliation).
        let rawManifest = try Data(contentsOf: first.root.appendingPathComponent("manifest.json"))
        let decoded = try JSONDecoder().decode(DownloadManifest.self, from: rawManifest)
        XCTAssertEqual(decoded.songs.values.filter { $0.state == .ready }.count, 500)

        let reloaded = store()
        let snap = reloaded.snapshot()
        XCTAssertEqual(snap.songs.count, 500)
        XCTAssertEqual(snap.readyAudioByURL.count, 500)
        XCTAssertEqual(snap.artByCoverURL.count, 25)
        XCTAssertTrue(snap.hasReadySongs)
        XCTAssertTrue(reloaded.missingArt().isEmpty)
    }

    func testInitReconcilesWaitingSongWhoseAudioFileAlreadyExistsOnDisk() throws {
        let first = store()
        try first.keep(album("a"), songs: [song(1), song(2), song(3)], appending: false)

        // Deliver song 1 without flushing manifest.json to simulate a crash mid-batch.
        try deliver(1, to: first)
        XCTAssertTrue(first.isDirty)

        // Confirm manifest.json on disk still records song 1 as .waiting.
        let beforeCrashData = try Data(contentsOf: first.root.appendingPathComponent("manifest.json"))
        let beforeCrashManifest = try JSONDecoder().decode(DownloadManifest.self, from: beforeCrashData)
        XCTAssertEqual(beforeCrashManifest.songs[1]?.state, .waiting)

        // Place an empty 0-byte file for song 2; reconciliation must ignore invalid empty files.
        let emptyFile = first.audioFile(song(2))
        try FileManager.default.createDirectory(
            at: emptyFile.deletingLastPathComponent(), withIntermediateDirectories: true
        )
        try Data().write(to: emptyFile)

        // Reload store after simulated crash.
        let recovered = store()
        XCTAssertEqual(recovered.manifest.songs[1]?.state, .ready)
        XCTAssertEqual(recovered.manifest.songs[1]?.bytes, 7)
        XCTAssertEqual(recovered.localAudio(for: url(1)), recovered.audioFile(song(1)))
        XCTAssertEqual(recovered.manifest.songs[2]?.state, .waiting)
        XCTAssertNil(recovered.localAudio(for: url(2)))
        XCTAssertEqual(recovered.manifest.songs[3]?.state, .waiting)

        let snap = recovered.snapshot()
        XCTAssertEqual(snap.readyAudioByURL[url(1)], recovered.audioFile(song(1)))
        XCTAssertEqual(snap.readyBytes, 7)
        XCTAssertTrue(snap.hasReadySongs)

        // Flushing persists the reconciled state back to manifest.json.
        XCTAssertTrue(recovered.isDirty)
        XCTAssertTrue(try recovered.flushIfNeeded())
        let afterFlushData = try Data(contentsOf: recovered.root.appendingPathComponent("manifest.json"))
        let afterFlushManifest = try JSONDecoder().decode(DownloadManifest.self, from: afterFlushData)
        XCTAssertEqual(afterFlushManifest.songs[1]?.state, .ready)
        XCTAssertEqual(afterFlushManifest.songs[1]?.bytes, 7)
    }

    func testIncrementalSnapshotMatchesFullRebuildAcrossAllMutations() throws {
        func assertMatchesFullRebuild(
            _ store: DownloadStore,
            waitsForWifi: Bool = false,
            file: StaticString = #filePath,
            line: UInt = #line
        ) {
            let snap = store.snapshot(waitsForWifi: waitsForWifi)
            var expectedAudio: [String: URL] = [:]
            var expectedArt: [String: URL] = [:]
            var expectedBytes: Int64 = 0

            for song in store.manifest.songs.values {
                if song.state == .ready {
                    expectedBytes += song.bytes
                    if expectedAudio[song.url] == nil {
                        expectedAudio[song.url] = store.audioFile(song)
                    }
                }
                if let cover = song.artwork, expectedArt[cover] == nil {
                    let artURL = store.artFile(cover)
                    if FileManager.default.fileExists(atPath: artURL.path) {
                        expectedArt[cover] = artURL
                    }
                }
            }
            for collection in store.manifest.collections {
                if let cover = collection.artwork, expectedArt[cover] == nil {
                    let artURL = store.artFile(cover)
                    if FileManager.default.fileExists(atPath: artURL.path) {
                        expectedArt[cover] = artURL
                    }
                }
            }

            XCTAssertEqual(snap.readyAudioByURL, expectedAudio, file: file, line: line)
            XCTAssertEqual(snap.artByCoverURL, expectedArt, file: file, line: line)
            XCTAssertEqual(snap.readyBytes, expectedBytes, file: file, line: line)
            XCTAssertEqual(snap.hasReadySongs, !expectedAudio.isEmpty, file: file, line: line)
            XCTAssertEqual(snap.waitsForWifi, waitsForWifi, file: file, line: line)
        }

        let store = store()
        let sharedCover = "https://music.example.com/cover/shared"
        let uniqueCover = "https://music.example.com/cover/unique"
        let collectionCover = "https://music.example.com/cover/collection"

        assertMatchesFullRebuild(store)

        try store.keep(
            album("a"),
            songs: [song(1, art: uniqueCover), song(2, art: sharedCover)],
            appending: false
        )
        assertMatchesFullRebuild(store)

        try deliver(1, to: store)
        assertMatchesFullRebuild(store)

        let tmpShared = parent.appendingPathComponent("cover-shared")
        try Data("shared".utf8).write(to: tmpShared)
        try store.takeArt(tmpShared, cover: sharedCover)
        assertMatchesFullRebuild(store)

        try store.failed(song: 2, from: url(2), because: .server)
        assertMatchesFullRebuild(store)

        let collectionB = DownloadCollection(
            id: "b", title: "Album B", subtitle: "Artist", artwork: collectionCover, songIds: []
        )
        try store.keep(collectionB, songs: [song(3, art: sharedCover)], appending: false)
        assertMatchesFullRebuild(store, waitsForWifi: true)

        let tmpCollection = parent.appendingPathComponent("cover-collection")
        try Data("collection".utf8).write(to: tmpCollection)
        try store.takeArt(tmpCollection, cover: collectionCover)
        assertMatchesFullRebuild(store)

        try deliver(3, to: store)
        assertMatchesFullRebuild(store)

        try store.retryFailed()
        assertMatchesFullRebuild(store)

        try deliver(2, to: store)
        assertMatchesFullRebuild(store)

        try store.keep(collectionB, songs: [song(4, art: uniqueCover)], appending: true)
        assertMatchesFullRebuild(store)

        try store.remove(song: 1)
        assertMatchesFullRebuild(store)

        try store.remove(collection: "a")
        assertMatchesFullRebuild(store)

        try store.removeAll()
        assertMatchesFullRebuild(store)
    }

    func testBeforeAndAfterBenchmarkFor500SongCompletionsAndSnapshots() throws {
        let covers = (1...25).map { "https://music.example.com/cover/\($0)" }
        let songs = (1...500).map { id in
            song(id, art: covers[(id - 1) % covers.count])
        }
        let playlist = DownloadCollection(
            id: "bench-playlist", title: "Benchmark 500", subtitle: "500 tracks",
            artwork: covers[0], songIds: songs.map(\.id)
        )

        // Pre-stage temporary audio files outside the timed loops.
        var beforeTempFiles: [URL] = []
        var afterTempFiles: [URL] = []
        beforeTempFiles.reserveCapacity(500)
        afterTempFiles.reserveCapacity(500)
        for id in 1...500 {
            let payload = Data("audio-payload-\(id)".utf8)
            let beforeTmp = parent.appendingPathComponent("before-\(id).tmp")
            let afterTmp = parent.appendingPathComponent("after-\(id).tmp")
            try payload.write(to: beforeTmp)
            try payload.write(to: afterTmp)
            beforeTempFiles.append(beforeTmp)
            afterTempFiles.append(afterTmp)
        }

        // Baseline ("before"): per-song immediate manifest write (flushThreshold = 1).
        let beforeStore = DownloadStore(parent: parent, owner: "bench|before", flushThreshold: 1)
        try beforeStore.keep(playlist, songs: songs, appending: false)
        for (index, cover) in covers.enumerated() {
            let tmp = parent.appendingPathComponent("before-cover-\(index)")
            try Data("img".utf8).write(to: tmp)
            try beforeStore.takeArt(tmp, cover: cover)
        }
        let beforeStart = ProcessInfo.processInfo.systemUptime
        for id in 1...500 {
            try beforeStore.take(beforeTempFiles[id - 1], song: id, from: url(id))
            _ = beforeStore.snapshot()
        }
        let beforeElapsed = ProcessInfo.processInfo.systemUptime - beforeStart
        let beforeBytes = beforeStore.manifestBytesWritten
        let beforeWrites = beforeStore.manifestWriteCount

        // Optimized ("after"): coalesced manifest writes (default threshold = 25) + incremental snapshots.
        let afterStore = DownloadStore(parent: parent, owner: "bench|after")
        try afterStore.keep(playlist, songs: songs, appending: false)
        for (index, cover) in covers.enumerated() {
            let tmp = parent.appendingPathComponent("after-cover-\(index)")
            try Data("img".utf8).write(to: tmp)
            try afterStore.takeArt(tmp, cover: cover)
        }
        let afterStart = ProcessInfo.processInfo.systemUptime
        for id in 1...500 {
            try afterStore.take(afterTempFiles[id - 1], song: id, from: url(id))
            _ = afterStore.snapshot()
        }
        try afterStore.flushIfNeeded()
        let afterElapsed = ProcessInfo.processInfo.systemUptime - afterStart
        let afterBytes = afterStore.manifestBytesWritten
        let afterWrites = afterStore.manifestWriteCount

        XCTAssertEqual(beforeWrites, 501)
        XCTAssertLessThanOrEqual(afterWrites, 25)
        XCTAssertGreaterThan(beforeBytes, 0)
        XCTAssertGreaterThan(afterBytes, 0)
        XCTAssertGreaterThanOrEqual(Double(beforeBytes) / Double(afterBytes), 10.0)
        XCTAssertLessThan(afterElapsed, beforeElapsed)
        XCTAssertEqual(afterStore.snapshot().readyAudioByURL.count, 500)
        XCTAssertEqual(afterStore.snapshot().artByCoverURL.count, 25)
    }

    func testNotificationCoalescerCoalescesRapidCompletionsAndPostsImmediately() {
        let ioQueue = DispatchQueue(label: "test.downloads.io")
        var deliveredCount = 0
        var deliveredOnMain = true
        var onDelivery: (() -> Void)?

        let coalescer = NotificationCoalescer(delay: 0.3, queue: .main) {
            deliveredCount += 1
            if !Thread.isMainThread {
                deliveredOnMain = false
            }
            onDelivery?()
        }

        // 1. Rapid burst of 50 completions within 300ms coalesces into a single main-thread notification.
        let burstExpectation = expectation(description: "coalesced burst delivers once")
        onDelivery = { burstExpectation.fulfill() }

        ioQueue.async {
            for _ in 0..<50 {
                coalescer.schedule()
            }
        }
        wait(for: [burstExpectation], timeout: 1.0)

        // Wait briefly past the window to confirm no second notification fires.
        let settleExpectation = expectation(description: "no duplicate notification after burst")
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.15) {
            settleExpectation.fulfill()
        }
        wait(for: [settleExpectation], timeout: 1.0)
        XCTAssertEqual(deliveredCount, 1)
        XCTAssertTrue(deliveredOnMain)

        // 2. Immediate trigger (used by remove/open) fires immediately and cancels any pending coalesced post.
        let immediateExpectation = expectation(description: "immediate trigger delivers right away")
        let triggerTime = ProcessInfo.processInfo.systemUptime
        var immediateElapsed: TimeInterval = 0
        onDelivery = {
            immediateElapsed = ProcessInfo.processInfo.systemUptime - triggerTime
            immediateExpectation.fulfill()
        }

        ioQueue.async {
            coalescer.schedule()
            coalescer.triggerImmediately()
        }
        wait(for: [immediateExpectation], timeout: 0.2)
        XCTAssertLessThan(immediateElapsed, 0.2)

        // Wait past the original 300ms coalescing window to ensure the cancelled work item does not fire.
        let noDuplicateExpectation = expectation(description: "cancelled scheduled work item does not fire")
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.4) {
            noDuplicateExpectation.fulfill()
        }
        wait(for: [noDuplicateExpectation], timeout: 1.0)
        XCTAssertEqual(deliveredCount, 2)
    }

    func testBusyServerPausesTheWholeQueueOnceAndLongerEachTime() {
        var backoff = DownloadBackoff()
        let jobs = (1...6).map { DownloadJob.song(owner: "a", id: $0, url: "https://x/\($0)") }
        XCTAssertEqual(backoff.remaining(at: 100), 0)

        // Six transfers under way come back refused together: one pause, not six doublings.
        for job in jobs {
            XCTAssertTrue(backoff.serverBusy(job, retryAfter: nil, at: 100))
        }
        XCTAssertEqual(backoff.remaining(at: 100), 5)
        XCTAssertEqual(backoff.remaining(at: 105), 0)

        // Still busy after the pause: wait longer, up to the limit.
        _ = backoff.serverBusy(jobs[0], retryAfter: nil, at: 105)
        XCTAssertEqual(backoff.remaining(at: 105), 10)
        var now: TimeInterval = 115
        for _ in 0..<8 {
            _ = backoff.serverBusy(jobs[1], retryAfter: nil, at: now)
            now += backoff.remaining(at: now)
        }
        _ = backoff.serverBusy(jobs[2], retryAfter: nil, at: now)
        XCTAssertEqual(backoff.remaining(at: now), DownloadBackoff.longestPause)

        // A song that arrives brings the pauses back to the first one.
        now += DownloadBackoff.longestPause
        backoff.succeeded(jobs[2])
        _ = backoff.serverBusy(jobs[3], retryAfter: nil, at: now)
        XCTAssertEqual(backoff.remaining(at: now), DownloadBackoff.firstPause)
    }

    func testBusyServerRetryAfterIsHonouredWithinLimits() {
        let job = DownloadJob.song(owner: "a", id: 1, url: "https://x/1")
        var backoff = DownloadBackoff()
        _ = backoff.serverBusy(job, retryAfter: 60, at: 0)
        XCTAssertEqual(backoff.remaining(at: 0), 60)
        // A shorter answer during the pause never cuts it short.
        _ = backoff.serverBusy(job, retryAfter: 2, at: 10)
        XCTAssertEqual(backoff.remaining(at: 10), 50)

        var greedy = DownloadBackoff()
        _ = greedy.serverBusy(job, retryAfter: 86_400, at: 0)
        XCTAssertEqual(greedy.remaining(at: 0), DownloadBackoff.longestPause)

        XCTAssertEqual(DownloadBackoff.retryAfter(" 2 "), 2)
        XCTAssertNil(DownloadBackoff.retryAfter(nil))
        XCTAssertNil(DownloadBackoff.retryAfter("-5"))
        XCTAssertNil(DownloadBackoff.retryAfter("Tue, 22 Dec 2026 15:00:00 GMT"))
    }

    func testSongTheServerCanNeverDeliverIsGivenUp() {
        let stuck = DownloadJob.song(owner: "a", id: 1, url: "https://x/1")
        let other = DownloadJob.song(owner: "a", id: 2, url: "https://x/2")
        var backoff = DownloadBackoff()
        var now: TimeInterval = 0
        for _ in 1..<DownloadBackoff.maxBusyAnswers {
            XCTAssertTrue(backoff.serverBusy(stuck, retryAfter: nil, at: now))
            backoff.succeeded(other) // the others arriving does not clear its count
            now += backoff.remaining(at: now)
        }
        XCTAssertFalse(backoff.serverBusy(stuck, retryAfter: nil, at: now))
    }

    func testBusyStatusesAreAboutTheServerNotTheSong() {
        for status in [429, 502, 503, 504] {
            XCTAssertEqual(
                SongDownloadDisposition.classify(status: status, mimeType: nil, attempt: 5, maxServerRetries: 2),
                .busy
            )
        }
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 500, mimeType: nil, attempt: 0, maxServerRetries: 2),
            .retry
        )
    }

    func testSongDownloadDispositionClassifiesHtmlLoginResponsesAsAuth() {
        // 200/206 HTML responses from login pages or SSO proxies map to .auth so re-auth retries them.
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 200, mimeType: "text/html", attempt: 0, maxServerRetries: 2),
            .fail(.auth)
        )
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 206, mimeType: "text/html", attempt: 0, maxServerRetries: 2),
            .fail(.auth)
        )
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 200, mimeType: "application/xhtml+xml", attempt: 0, maxServerRetries: 2),
            .fail(.auth)
        )
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 200, mimeType: " TEXT/HTML ", attempt: 0, maxServerRetries: 2),
            .fail(.auth)
        )

        // Valid audio and octet-stream responses are accepted.
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 200, mimeType: "audio/flac", attempt: 0, maxServerRetries: 2),
            .accept
        )
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 206, mimeType: "application/octet-stream", attempt: 0, maxServerRetries: 2),
            .accept
        )

        // Non-HTML unexpected 200 responses still record .server.
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 200, mimeType: "application/json", attempt: 0, maxServerRetries: 2),
            .fail(.server)
        )
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 200, mimeType: nil, attempt: 0, maxServerRetries: 2),
            .fail(.server)
        )

        // Existing HTTP error mappings remain intact.
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 401, mimeType: "text/html", attempt: 0, maxServerRetries: 2),
            .fail(.auth)
        )
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 403, mimeType: "text/html", attempt: 0, maxServerRetries: 2),
            .fail(.gone)
        )
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 404, mimeType: "text/html", attempt: 0, maxServerRetries: 2),
            .fail(.gone)
        )
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 429, mimeType: "text/plain", attempt: 0, maxServerRetries: 2),
            .busy
        )
        XCTAssertEqual(
            SongDownloadDisposition.classify(status: 500, mimeType: "text/plain", attempt: 2, maxServerRetries: 2),
            .fail(.server)
        )
    }

    func testServerOriginNormalizationAndOwnerOriginMatching() throws {
        XCTAssertEqual(
            DownloadStore.serverOrigin(of: try XCTUnwrap(URL(string: "https://MUSIC.EXAMPLE.COM:443/overview"))),
            "https://music.example.com"
        )
        XCTAssertEqual(
            DownloadStore.serverOrigin(of: try XCTUnwrap(URL(string: "http://music.example.com:80/api"))),
            "http://music.example.com"
        )
        XCTAssertEqual(
            DownloadStore.serverOrigin(of: try XCTUnwrap(URL(string: "https://music.example.com:8443/overview"))),
            "https://music.example.com:8443"
        )
        XCTAssertNil(DownloadStore.serverOrigin(of: try XCTUnwrap(URL(string: "capacitor://localhost"))))

        XCTAssertEqual(
            DownloadStore.ownerOrigin(of: "https://music.example.com|user-1"),
            "https://music.example.com"
        )
        XCTAssertEqual(
            DownloadStore.ownerOrigin(of: "https://music.example.com:8443|user|with|pipes"),
            "https://music.example.com:8443"
        )
        XCTAssertNil(DownloadStore.ownerOrigin(of: "https://music.example.com"))
        XCTAssertNil(DownloadStore.ownerOrigin(of: "https://music.example.com/path|user-1"))
        XCTAssertNil(DownloadStore.ownerOrigin(of: "server|me"))

        let serverA = try XCTUnwrap(URL(string: "https://a.example.com/overview"))
        let serverB = try XCTUnwrap(URL(string: "https://b.example.com/overview"))
        let serverAPort = try XCTUnwrap(URL(string: "https://a.example.com:8443/overview"))
        let bundled = try XCTUnwrap(URL(string: "capacitor://localhost"))

        XCTAssertTrue(DownloadStore.owner("https://a.example.com|user-1", matchesServerOrigin: serverA))
        XCTAssertTrue(DownloadStore.owner("https://A.EXAMPLE.COM:443|user-1", matchesServerOrigin: serverA))
        XCTAssertFalse(DownloadStore.owner("https://a.example.com|user-1", matchesServerOrigin: serverB))
        XCTAssertFalse(DownloadStore.owner("https://a.example.com|user-1", matchesServerOrigin: serverAPort))
        XCTAssertFalse(DownloadStore.owner("https://a.example.com|user-1", matchesServerOrigin: bundled))
        XCTAssertFalse(DownloadStore.owner("https://a.example.com|user-1", matchesServerOrigin: nil))
    }

    func testSnapshotBelongsOnlyToItsServerOriginAndDiskFilesSurviveReopen() throws {
        let serverA = try XCTUnwrap(URL(string: "https://a.example.com/overview"))
        let serverB = try XCTUnwrap(URL(string: "https://b.example.com/overview"))
        let ownerA = "https://a.example.com|user-1"

        let first = store(ownerA)
        try first.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: first)

        let snapA = first.snapshot()
        XCTAssertTrue(snapA.hasReadySongs)
        XCTAssertTrue(snapA.belongs(toServerOrigin: serverA))
        XCTAssertFalse(snapA.belongs(toServerOrigin: serverB))
        XCTAssertFalse(snapA.belongs(toServerOrigin: nil))
        XCTAssertFalse(DownloadSnapshot.empty.belongs(toServerOrigin: serverA))

        // Reopening Server A's store later restores previously downloaded files from disk.
        let reopened = store(ownerA)
        let restored = reopened.snapshot()
        XCTAssertTrue(restored.hasReadySongs)
        XCTAssertTrue(restored.belongs(toServerOrigin: serverA))
        XCTAssertEqual(restored.readyAudioByURL[url(1)], reopened.localAudio(for: url(1)))
    }

    func testDownloadSchedulerHandlesOutOfOrderPendingCompletionCompactionPruneAndHalt() {
        let jobs: [DownloadJob] = (1...24).map { .song(owner: "me", id: $0, url: url($0)) }
        var scheduler = DownloadScheduler(maxConcurrent: 4)
        scheduler.reconcile(wanted: Set(jobs), active: [])

        let initial = scheduler.takeNextBatch()
        XCTAssertEqual(initial, Array(jobs[0..<4]))

        // Complete still-pending jobs out of order (first pending, middle pending, last pending).
        let tombstoned: Set<DownloadJob> = [jobs[4], jobs[12], jobs[23]]
        for job in tombstoned {
            scheduler.complete(job)
        }
        let expectedRemaining = jobs.dropFirst(4).filter { !tombstoned.contains($0) }
        XCTAssertEqual(scheduler.pending, Array(expectedRemaining))

        // Drain the rest in batches, crossing the >50% compaction threshold.
        var dispatched = initial
        var inFlight = initial
        while !inFlight.isEmpty {
            let finished = inFlight.removeFirst()
            scheduler.complete(finished)
            let next = scheduler.takeNextBatch()
            inFlight.append(contentsOf: next)
            dispatched.append(contentsOf: next)
        }
        XCTAssertEqual(dispatched.count, jobs.count - tombstoned.count)
        XCTAssertTrue(dispatched.allSatisfy { !tombstoned.contains($0) })
        XCTAssertEqual(dispatched, jobs.filter { !tombstoned.contains($0) })
        XCTAssertTrue(scheduler.active.isEmpty)
        XCTAssertTrue(scheduler.pending.isEmpty)
        XCTAssertFalse(scheduler.hasPendingToStart)

        // Completing every still-pending job leaves only tombstones: hasPendingToStart must be false.
        scheduler.reconcile(wanted: Set(jobs.prefix(10)), active: [])
        let firstBatch = scheduler.takeNextBatch()
        for pendingJob in jobs[4..<10] {
            scheduler.complete(pendingJob)
        }
        scheduler.complete(firstBatch[0])
        XCTAssertEqual(scheduler.availableSlots, 1)
        XCTAssertFalse(scheduler.hasPendingToStart)
        XCTAssertTrue(scheduler.pending.isEmpty)
        XCTAssertTrue(scheduler.takeNextBatch().isEmpty)

        // Prune after advancing pendingHead, clearPending, and halt all maintain consistent state.
        scheduler.reconcile(wanted: Set(jobs), active: [])
        let activeBatch = scheduler.takeNextBatch()
        let keepAfterPrune = Set([activeBatch[0], jobs[10], jobs[15], jobs[20]])
        scheduler.prune(wanted: keepAfterPrune)
        XCTAssertEqual(scheduler.active, [activeBatch[0]])
        XCTAssertEqual(scheduler.pending, [jobs[10], jobs[15], jobs[20]])
        XCTAssertTrue(scheduler.hasPendingToStart)

        scheduler.clearPending()
        XCTAssertTrue(scheduler.pending.isEmpty)
        XCTAssertFalse(scheduler.hasPendingToStart)
        XCTAssertEqual(scheduler.active, [activeBatch[0]])

        let halted = scheduler.halt()
        XCTAssertEqual(halted, [activeBatch[0]])
        XCTAssertTrue(scheduler.active.isEmpty)
        XCTAssertTrue(scheduler.pending.isEmpty)
        XCTAssertFalse(scheduler.hasPendingToStart)
    }

    func testDownloadSchedulerDrains2000JobsInPriorityOrderWithLinearScaling() {
        var wanted: Set<DownloadJob> = []
        wanted.reserveCapacity(2000)
        for i in 1...1900 {
            wanted.insert(.song(owner: "me", id: i, url: url(i)))
        }
        for i in 1...100 {
            wanted.insert(.art(owner: "me", cover: String(format: "https://music.example.com/cover/%04d", i)))
        }

        var scheduler = DownloadScheduler(maxConcurrent: DownloadScheduler.defaultMaxConcurrent)
        scheduler.reconcile(wanted: wanted, active: [])

        let start = ProcessInfo.processInfo.systemUptime
        var inFlight = scheduler.takeNextBatch()
        var dispatched = inFlight
        dispatched.reserveCapacity(2000)
        var peakActive = scheduler.active.count
        var inFlightHead = 0
        while inFlightHead < inFlight.count {
            let finished = inFlight[inFlightHead]
            inFlightHead += 1
            scheduler.complete(finished)
            let next = scheduler.takeNextBatch()
            inFlight.append(contentsOf: next)
            dispatched.append(contentsOf: next)
            peakActive = max(peakActive, scheduler.active.count)
        }
        let elapsed = ProcessInfo.processInfo.systemUptime - start

        XCTAssertEqual(peakActive, DownloadScheduler.defaultMaxConcurrent)
        XCTAssertEqual(dispatched.count, 2000)
        XCTAssertTrue(scheduler.active.isEmpty)
        XCTAssertTrue(scheduler.pending.isEmpty)
        XCTAssertFalse(scheduler.hasPendingToStart)
        XCTAssertEqual(dispatched, wanted.sorted(by: DownloadJob.isOrderedBefore))
        XCTAssertLessThan(elapsed, 2.0)
    }

    func testIncrementalLookupUpdatesWithoutRetainedSnapshotsMatchStoreSnapshot() throws {
        var failNextManifestWrite = false
        let owner = "https://music.example.com|user-1"
        let first = store(owner, manifestWriter: { data, url, atomic in
            if failNextManifestWrite {
                throw NSError(domain: NSPOSIXErrorDomain, code: Int(ENOSPC))
            }
            try DownloadStore.defaultManifestWriter(data, url, atomic)
        })

        let covers = (1...25).map { "https://music.example.com/cover/\($0)" }
        let songs = (1...500).map { id in
            song(id, art: covers[(id - 1) % covers.count])
        }
        let playlist = DownloadCollection(
            id: "bulk-lookup", title: "Bulk Lookup", subtitle: "500 tracks",
            artwork: covers[0], songIds: songs.map(\.id)
        )

        var readyAudioIndex: [String: URL] = [:]
        var artIndex: [String: URL] = [:]
        func syncFromStore() {
            let index = first.lookupIndex()
            XCTAssertEqual(index.owner, owner)
            readyAudioIndex = index.readyAudioByURL
            artIndex = index.artByCoverURL
        }

        try first.keep(playlist, songs: songs, appending: false)
        syncFromStore()

        for (index, cover) in covers.enumerated() {
            let tmp = parent.appendingPathComponent("bulk-cover-\(index)")
            try Data("img-\(index)".utf8).write(to: tmp)
            try first.takeArt(tmp, cover: cover)
            if let file = first.localArt(for: cover) {
                artIndex[cover] = file
            }
        }

        // Complete 499 songs with O(1) incremental lookup updates and no retained snapshot.
        for id in 1...499 {
            try deliver(id, to: first)
            if let file = first.localAudio(for: url(id)), readyAudioIndex[url(id)] == nil {
                readyAudioIndex[url(id)] = file
            }
        }

        let afterBulk = first.snapshot(waitsForWifi: false)
        XCTAssertEqual(readyAudioIndex, afterBulk.readyAudioByURL)
        XCTAssertEqual(artIndex, afterBulk.artByCoverURL)
        XCTAssertEqual(!readyAudioIndex.isEmpty, afterBulk.hasReadySongs)
        XCTAssertEqual(first.lookupIndex().readyAudioByURL, afterBulk.readyAudioByURL)
        XCTAssertEqual(first.lookupIndex().artByCoverURL, afterBulk.artByCoverURL)

        // Simulate ENOSPC on the 500th song's threshold flush: take() already moved the file and
        // updated readyAudioByURL before markDirty() threw, so syncing via lookupIndex() keeps it visible.
        failNextManifestWrite = true
        XCTAssertThrowsError(try deliver(500, to: first)) { error in
            XCTAssertTrue(DownloadStore.isOutOfSpaceError(error))
        }
        syncFromStore()
        XCTAssertEqual(readyAudioIndex[url(500)], first.localAudio(for: url(500)))
        XCTAssertEqual(readyAudioIndex.count, 500)
        XCTAssertEqual(readyAudioIndex, first.snapshot().readyAudioByURL)

        failNextManifestWrite = false
        try first.remove(song: 1)
        syncFromStore()
        XCTAssertEqual(readyAudioIndex, first.snapshot().readyAudioByURL)
        XCTAssertEqual(artIndex, first.snapshot().artByCoverURL)

        try first.removeAll()
        syncFromStore()
        XCTAssertTrue(readyAudioIndex.isEmpty)
        XCTAssertTrue(artIndex.isEmpty)
        XCTAssertEqual(readyAudioIndex, first.snapshot().readyAudioByURL)
        XCTAssertEqual(artIndex, first.snapshot().artByCoverURL)
    }

    func testDownloadDeltaAccumulatorCoalescesOnlyChangedSongsAndTracksMonotonicVersions() throws {
        let store = store()
        let accumulator = DownloadDeltaAccumulator()

        try store.keep(album("a"), songs: [song(1), song(2), song(3)], appending: false)
        accumulator.recordStructuralChange(
            changedSongIds: [1, 2, 3],
            removedSongIds: [],
            collectionsChanged: true
        )
        XCTAssertEqual(accumulator.version, 1)
        accumulator.markSynced()
        XCTAssertNil(accumulator.drain(from: store, waitsForWifi: false))

        // Two songs complete within one coalesced window: only those 2 songs are emitted.
        try deliver(1, to: store)
        accumulator.recordSongChanged(1)
        try deliver(3, to: store)
        accumulator.recordSongChanged(3)

        let delta = try XCTUnwrap(accumulator.drain(from: store, waitsForWifi: true))
        XCTAssertEqual(delta.baseVersion, 1)
        XCTAssertEqual(delta.version, 3)
        XCTAssertFalse(delta.fullSync)
        XCTAssertEqual(delta.songs.map(\.id), [1, 3])
        XCTAssertTrue(delta.songs.allSatisfy { $0.state == .ready })
        XCTAssertEqual(delta.removedSongIds, [])
        XCTAssertNil(delta.collections)
        XCTAssertEqual(delta.bytes, store.readyBytes)
        XCTAssertTrue(delta.waitsForWifi)
        XCTAssertFalse(delta.coverArrived)

        // Draining again with no new mutations returns nil.
        XCTAssertNil(accumulator.drain(from: store, waitsForWifi: true))

        // Cover arrival sets coverArrived without serializing songs or collections.
        accumulator.recordCoverArrived()
        let coverDelta = try XCTUnwrap(accumulator.drain(from: store, waitsForWifi: false))
        XCTAssertEqual(coverDelta.baseVersion, 3)
        XCTAssertEqual(coverDelta.version, 4)
        XCTAssertTrue(coverDelta.coverArrived)
        XCTAssertTrue(coverDelta.songs.isEmpty)
        XCTAssertNil(coverDelta.collections)
    }

    func testDownloadDeltaAccumulatorHandlesRemovalsAndFullSyncCollapse() throws {
        let store = store()
        let accumulator = DownloadDeltaAccumulator()

        try store.keep(album("a"), songs: [song(1), song(2)], appending: false)
        accumulator.markSynced()

        // Song 1 changes, then is removed before drain: should appear only in removedSongIds.
        try deliver(1, to: store)
        accumulator.recordSongChanged(1)
        try store.remove(song: 1)
        accumulator.recordStructuralChange(changedSongIds: [], removedSongIds: [1], collectionsChanged: true)

        let removalDelta = try XCTUnwrap(accumulator.drain(from: store, waitsForWifi: false))
        XCTAssertFalse(removalDelta.fullSync)
        XCTAssertTrue(removalDelta.songs.isEmpty)
        XCTAssertEqual(removalDelta.removedSongIds, [1])
        XCTAssertEqual(removalDelta.collections?.map(\.songIds), [[2]])

        // Full sync collapses any prior pending song updates in the same window.
        accumulator.recordSongChanged(2)
        accumulator.recordFullSync()
        let fullDelta = try XCTUnwrap(accumulator.drain(from: store, waitsForWifi: false))
        XCTAssertTrue(fullDelta.fullSync)
        XCTAssertTrue(fullDelta.songs.isEmpty)
        XCTAssertTrue(fullDelta.removedSongIds.isEmpty)
        XCTAssertNil(fullDelta.collections)
        XCTAssertEqual(fullDelta.baseVersion, removalDelta.version)
        XCTAssertEqual(fullDelta.version, removalDelta.version + 2)
    }
}
