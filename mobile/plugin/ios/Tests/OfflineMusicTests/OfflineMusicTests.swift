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
}
