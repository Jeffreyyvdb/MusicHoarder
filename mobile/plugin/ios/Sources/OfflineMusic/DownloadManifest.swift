import Foundation

/// A song kept, or about to be kept, on the device.
public struct DownloadSong: Codable, Equatable, Sendable {
    public enum State: String, Codable, Sendable {
        /// Asked for, and not here yet. Also what a stopped transfer goes back to.
        case waiting
        case ready
        /// Given up on until it is asked for again; `failure` says why.
        case failed
    }

    public enum Failure: String, Codable, Sendable {
        /// The phone has no room for it.
        case space
        /// The phone has room, but could not save the file.
        case device
        /// The session expired before the song finished.
        case auth
        /// The server no longer has it, or this account may no longer play it.
        case gone
        /// The server answered with an error, or with something that is not audio.
        case server
        case network

        /// A later build may write a reason this one has not heard of. Going back to this build
        /// must not cost the whole manifest, so such a reason reads as `server`.
        public init(from decoder: Decoder) throws {
            let raw = try decoder.singleValueContainer().decode(String.self)
            self = Failure(rawValue: raw) ?? .server
        }
    }

    public let id: Int
    /// The address the player streams it from. The player knows a track by this, so it is also
    /// how a downloaded one is found.
    public var url: String
    /// Where the file comes from when that is not `url`: a smaller, compressed version of the song.
    /// The player still finds it by `url`.
    public var source: String?
    public var title: String
    public var artist: String
    public var album: String
    public var artwork: String?
    public var duration: Double?
    /// AVFoundation goes by a local file's extension to know what it holds.
    public var fileExtension: String
    public var state: State
    public var failure: Failure?
    public var bytes: Int64
    /// Epoch milliseconds when this track was last downloaded, queued, or played.
    public var lastUsedAt: Int64

    public init(id: Int, url: String, title: String, artist: String, album: String,
                artwork: String?, duration: Double?, fileExtension: String, source: String? = nil,
                lastUsedAt: Int64 = 0) {
        self.id = id
        self.url = url
        self.source = source
        self.title = title
        self.artist = artist
        self.album = album
        self.artwork = artwork
        self.duration = duration
        self.fileExtension = Self.safeExtension(fileExtension)
        state = .waiting
        failure = nil
        bytes = 0
        self.lastUsedAt = lastUsedAt
    }

    private enum CodingKeys: String, CodingKey {
        case id, url, source, title, artist, album, artwork, duration, fileExtension, state, failure, bytes, lastUsedAt
    }

    public init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        id = try container.decode(Int.self, forKey: .id)
        url = try container.decode(String.self, forKey: .url)
        source = try container.decodeIfPresent(String.self, forKey: .source)
        title = try container.decode(String.self, forKey: .title)
        artist = try container.decode(String.self, forKey: .artist)
        album = try container.decode(String.self, forKey: .album)
        artwork = try container.decodeIfPresent(String.self, forKey: .artwork)
        duration = try container.decodeIfPresent(Double.self, forKey: .duration)
        fileExtension = try container.decode(String.self, forKey: .fileExtension)
        state = try container.decode(State.self, forKey: .state)
        failure = try container.decodeIfPresent(Failure.self, forKey: .failure)
        bytes = try container.decode(Int64.self, forKey: .bytes)
        lastUsedAt = try container.decodeIfPresent(Int64.self, forKey: .lastUsedAt) ?? 0
    }

    /// What a transfer asks for, and answers to.
    public var address: String { source ?? url }

    public var fileName: String { "\(id).\(fileExtension)" }

    /// It becomes part of a file name, and arrives from a web page.
    static func safeExtension(_ raw: String) -> String {
        let lower = raw.lowercased()
        let plain = lower.unicodeScalars.allSatisfy {
            ("a"..."z").contains($0) || ("0"..."9").contains($0)
        }
        return plain && (1...5).contains(lower.count) ? lower : "mp3"
    }
}

/// What the user asked to keep: an album, a playlist, the favourites, or songs picked one by one.
public struct DownloadCollection: Codable, Equatable, Sendable {
    public let id: String
    public var title: String
    public var subtitle: String
    public var artwork: String?
    public var songIds: [Int]

    public init(id: String, title: String, subtitle: String, artwork: String?, songIds: [Int]) {
        self.id = id
        self.title = title
        self.subtitle = subtitle
        self.artwork = artwork
        self.songIds = songIds
    }
}

/// One account's downloads. A song is here for as long as a collection names it, so an album and a
/// playlist that share one share its file too.
public struct DownloadManifest: Codable, Equatable, Sendable {
    public private(set) var songs: [Int: DownloadSong]
    public private(set) var collections: [DownloadCollection]

    public init() {
        songs = [:]
        collections = []
    }

    public var waiting: [DownloadSong] {
        songs.values.filter { $0.state == .waiting }.sorted { $0.id < $1.id }
    }

    public static func nowMs() -> Int64 {
        Int64(Date().timeIntervalSince1970 * 1000)
    }

    /// Keep `collection`, holding exactly these songs, or these as well when `appending`. Asking
    /// again is how a changed playlist is brought up to date and a failed song retried: what is
    /// here already stays, in the quality it was downloaded in. Returns the files nothing names any
    /// more.
    public mutating func keep(_ collection: DownloadCollection, songs wanted: [DownloadSong],
                              appending: Bool, now: Int64 = DownloadManifest.nowMs()) -> [String] {
        var obsolete: [String] = []
        for song in wanted {
            guard let held = songs[song.id], held.url == song.url,
                  (held.source == song.source
                      ? held.fileExtension == song.fileExtension
                      : held.state == .ready) else {
                if let old = songs[song.id] { obsolete.append(old.fileName) }
                var inserted = song
                if inserted.lastUsedAt == 0 { inserted.lastUsedAt = now }
                songs[song.id] = inserted
                continue
            }
            var updated = song
            updated.source = held.source
            updated.fileExtension = held.fileExtension
            updated.state = held.state == .ready ? .ready : .waiting
            updated.bytes = held.bytes
            updated.lastUsedAt = max(held.lastUsedAt, now)
            songs[song.id] = updated
        }

        var next = collection
        var seen = Set<Int>()
        let at = collections.firstIndex { $0.id == collection.id }
        let before = appending ? at.map { collections[$0].songIds } ?? [] : []
        next.songIds = (before + wanted.map(\.id)).filter { seen.insert($0).inserted }
        if let at { collections[at] = next } else { collections.append(next) }
        return obsolete + dropUnnamed()
    }

    /// Returns the files nothing names any more.
    public mutating func remove(collection id: String) -> [String] {
        collections.removeAll { $0.id == id }
        return dropUnnamed()
    }

    /// Take one song out of every collection. Returns the files nothing names any more.
    public mutating func remove(song id: Int) -> [String] {
        for index in collections.indices { collections[index].songIds.removeAll { $0 == id } }
        collections.removeAll { $0.songIds.isEmpty }
        return dropUnnamed()
    }

    public mutating func arrived(song id: Int, from url: String, bytes: Int64, now: Int64 = DownloadManifest.nowMs()) {
        guard var song = songs[id], song.address == url else { return }
        song.state = .ready
        song.failure = nil
        song.bytes = bytes
        song.lastUsedAt = max(song.lastUsedAt, now)
        songs[id] = song
    }

    /// Marks the song matching `url` as recently used. Returns `true` if a song was updated.
    @discardableResult
    public mutating func touch(url: String, at now: Int64 = DownloadManifest.nowMs()) -> Bool {
        var touched = false
        for (id, var song) in songs where song.url == url {
            if now > song.lastUsedAt {
                song.lastUsedAt = now
                songs[id] = song
                touched = true
            }
        }
        return touched
    }

    public mutating func failed(song id: Int, from url: String, because failure: DownloadSong.Failure) {
        guard var song = songs[id], song.address == url, song.state == .waiting else { return }
        song.state = .failed
        song.failure = failure
        songs[id] = song
    }

    /// Transition every `.waiting` song to `.failed` with `failure`, leaving `.ready` and
    /// already-`.failed` songs unchanged.
    @discardableResult
    public mutating func failAllWaiting(because failure: DownloadSong.Failure) -> Int {
        var count = 0
        for id in songs.keys {
            guard var song = songs[id], song.state == .waiting else { continue }
            song.state = .failed
            song.failure = failure
            songs[id] = song
            count += 1
        }
        return count
    }

    /// A file that should be there is not: fetch it again.
    public mutating func lost(song id: Int) {
        songs[id]?.state = .waiting
        songs[id]?.bytes = 0
    }

    /// Ask again for the failed songs among `wanted`, as they are asked for now.
    public mutating func askAgain(_ wanted: [DownloadSong]) {
        for song in wanted where songs[song.id]?.state == .failed { songs[song.id] = song }
    }

    /// Move failed songs back to waiting so they are fetched again. When `only` is given, only
    /// songs that failed for that reason are reset (e.g. `.auth` once a valid session returns).
    @discardableResult
    public mutating func retryFailed(only reason: DownloadSong.Failure? = nil) -> Int {
        var reset = 0
        for id in songs.keys {
            guard var song = songs[id], song.state == .failed else { continue }
            if let reason, song.failure != reason { continue }
            song.state = .waiting
            song.failure = nil
            songs[id] = song
            reset += 1
        }
        return reset
    }

    private mutating func dropUnnamed() -> [String] {
        let named = Set(collections.flatMap(\.songIds))
        let gone = songs.values.filter { !named.contains($0.id) }
        for song in gone { songs[song.id] = nil }
        return gone.map(\.fileName)
    }
}
