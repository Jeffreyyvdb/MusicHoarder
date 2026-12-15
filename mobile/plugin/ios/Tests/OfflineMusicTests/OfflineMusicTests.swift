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

    private func store(_ owner: String = "server|me") -> DownloadStore {
        DownloadStore(parent: parent, owner: owner)
    }

    /// A finished transfer: a file somewhere temporary, handed to the store.
    private func deliver(_ id: Int, to store: DownloadStore, from address: String? = nil) throws {
        let temporary = parent.appendingPathComponent(UUID().uuidString)
        try Data("audio \(id)".utf8).write(to: temporary)
        try store.take(temporary, song: id, from: address ?? url(id))
    }

    func testADownloadedSongIsFoundByItsStreamAddressAfterARestart() throws {
        let first = store()
        first.keep(album("a"), songs: [song(1), song(2)], appending: false)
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
        store.keep(album("a"), songs: [song(1), song(2)], appending: false)
        store.keep(album("p"), songs: [song(2)], appending: false)
        try deliver(1, to: store)
        try deliver(2, to: store)
        let first = try XCTUnwrap(store.localAudio(for: url(1)))

        store.remove(collection: "a")
        XCTAssertFalse(FileManager.default.fileExists(atPath: first.path))
        XCTAssertNotNil(store.localAudio(for: url(2)))

        store.remove(collection: "p")
        XCTAssertNil(store.localAudio(for: url(2)))
        XCTAssertTrue(store.manifest.songs.isEmpty)
    }

    func testAskingAgainBringsAChangedPlaylistUpToDateAndKeepsWhatIsHere() throws {
        let store = store()
        store.keep(album("p"), songs: [song(1), song(2)], appending: false)
        try deliver(1, to: store)
        store.failed(song: 2, from: url(2), because: .server)
        XCTAssertEqual(store.manifest.songs[2]?.failure, .server)

        store.keep(album("p"), songs: [song(3), song(2), song(1)], appending: false)
        XCTAssertNotNil(store.localAudio(for: url(1)))
        XCTAssertEqual(store.manifest.waiting.map(\.id), [2, 3])
        XCTAssertEqual(store.manifest.collections.map(\.songIds), [[3, 2, 1]])

        store.keep(album("p"), songs: [song(3)], appending: false)
        XCTAssertNil(store.localAudio(for: url(1)))
    }

    func testPickedSongsAddUpInOneCollection() {
        let store = store()
        store.keep(album("songs"), songs: [song(1)], appending: true)
        store.keep(album("songs"), songs: [song(2)], appending: true)
        store.keep(album("songs"), songs: [song(1)], appending: true)
        XCTAssertEqual(store.manifest.collections.map(\.songIds), [[1, 2]])

        store.remove(song: 1)
        store.remove(song: 2)
        XCTAssertTrue(store.manifest.collections.isEmpty)
    }

    func testATransferForASongNoLongerWantedLeavesNothing() throws {
        let store = store()
        store.keep(album("a"), songs: [song(1)], appending: false)
        store.remove(collection: "a")
        try deliver(1, to: store)
        XCTAssertNil(store.localAudio(for: url(1)))
        XCTAssertTrue(store.manifest.songs.isEmpty)
    }

    func testASongFromANewAddressReplacesTheOldFile() throws {
        let store = store()
        store.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: store)
        let converted = url(1) + "?format=wav"
        store.keep(album("a"), songs: [song(1, url: converted, ext: "wav")], appending: false)
        XCTAssertNil(store.localAudio(for: url(1)))
        try deliver(1, to: store) // the old transfer, late
        XCTAssertEqual(store.manifest.songs[1]?.state, .waiting)
        try deliver(1, to: store, from: converted)
        XCTAssertEqual(store.localAudio(for: converted)?.pathExtension, "wav")
    }

    func testAMissingFileIsFetchedAgain() throws {
        let first = store()
        first.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: first)
        try FileManager.default.removeItem(at: try XCTUnwrap(first.localAudio(for: url(1))))
        XCTAssertEqual(store().manifest.waiting.map(\.id), [1])
    }

    func testAccountsDoNotSeeEachOthersSongs() throws {
        let mine = store("server|me")
        mine.keep(album("a"), songs: [song(1)], appending: false)
        try deliver(1, to: mine)
        let theirs = store("server|them")
        XCTAssertNil(theirs.localAudio(for: url(1)))
        theirs.removeAll()
        XCTAssertNotNil(store("server|me").localAudio(for: url(1)))
    }

    func testACoverStaysWhileSomethingNamesIt() throws {
        let cover = "https://music.example.com/cover/1"
        let store = store()
        store.keep(album("a"), songs: [song(1, art: cover)], appending: false)
        XCTAssertEqual(store.missingArt(), [cover])
        let temporary = parent.appendingPathComponent("cover")
        try Data("image".utf8).write(to: temporary)
        try store.takeArt(temporary, cover: cover)
        XCTAssertNotNil(store.localArt(for: cover))
        XCTAssertTrue(store.missingArt().isEmpty)
        store.remove(collection: "a")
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
        first.keep(album("a"), songs: [song(1, art: uniqueCover), song(2, art: sharedCover)], appending: false)
        first.keep(album("b"), songs: [song(3, art: sharedCover)], appending: false)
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
        first.remove(collection: "a")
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
        reloaded.removeAll()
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
        store.keep(collection, songs: [song(1, art: cover), song(2, art: cover)], appending: false)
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

        store.remove(collection: "a")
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
        store.keep(playlist, songs: songs, appending: false)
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
        first.keep(album("a"), songs: [song(1), song(2), song(3)], appending: false)
        try deliver(1, to: first)
        first.failed(song: 2, from: url(2), because: .auth)
        first.failed(song: 3, from: url(3), because: .space)

        XCTAssertEqual(first.manifest.songs[2]?.state, .failed)
        XCTAssertEqual(first.manifest.songs[2]?.failure, .auth)
        XCTAssertEqual(first.manifest.songs[3]?.failure, .space)

        // Selective retry (used on open(owner:)) resets only .auth failures.
        XCTAssertEqual(first.retryFailed(only: .auth), 1)
        let afterAuthRetry = store()
        XCTAssertEqual(afterAuthRetry.manifest.songs[1]?.state, .ready)
        XCTAssertEqual(afterAuthRetry.manifest.songs[2]?.state, .waiting)
        XCTAssertNil(afterAuthRetry.manifest.songs[2]?.failure)
        XCTAssertEqual(afterAuthRetry.manifest.songs[3]?.state, .failed)
        XCTAssertEqual(afterAuthRetry.manifest.songs[3]?.failure, .space)

        // Full retryFailed resets remaining failed songs without touching ready ones.
        XCTAssertEqual(afterAuthRetry.retryFailed(), 1)
        let afterFullRetry = store()
        XCTAssertEqual(afterFullRetry.manifest.songs[1]?.state, .ready)
        XCTAssertEqual(afterFullRetry.manifest.songs[3]?.state, .waiting)
        XCTAssertNil(afterFullRetry.manifest.songs[3]?.failure)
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
            .retry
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
        first.keep(album("a"), songs: [song(1)], appending: false)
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
}
