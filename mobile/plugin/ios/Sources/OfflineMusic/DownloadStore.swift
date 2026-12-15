import CryptoKit
import Foundation

/// An immutable point-in-time view of an account's downloads for lock-free/O(1) main-thread reads.
public struct DownloadSnapshot: Equatable, Sendable {
    public let owner: String?
    public let songs: [DownloadSong]
    public let collections: [DownloadCollection]
    public let readyBytes: Int64
    public let waitsForWifi: Bool
    public let readyAudioByURL: [String: URL]
    public let artByCoverURL: [String: URL]
    public let hasReadySongs: Bool

    public static let empty = DownloadSnapshot(
        owner: nil,
        songs: [],
        collections: [],
        readyBytes: 0,
        waitsForWifi: false,
        readyAudioByURL: [:],
        artByCoverURL: [:],
        hasReadySongs: false
    )

    public init(
        owner: String?,
        songs: [DownloadSong],
        collections: [DownloadCollection],
        readyBytes: Int64,
        waitsForWifi: Bool,
        readyAudioByURL: [String: URL],
        artByCoverURL: [String: URL],
        hasReadySongs: Bool
    ) {
        self.owner = owner
        self.songs = songs
        self.collections = collections
        self.readyBytes = readyBytes
        self.waitsForWifi = waitsForWifi
        self.readyAudioByURL = readyAudioByURL
        self.artByCoverURL = artByCoverURL
        self.hasReadySongs = hasReadySongs
    }

    /// Whether this snapshot's owner belongs to the same HTTP(S) origin as `serverURL`.
    public func belongs(toServerOrigin serverURL: URL?) -> Bool {
        guard let owner else { return false }
        return DownloadStore.owner(owner, matchesServerOrigin: serverURL)
    }
}

/// Where one account's downloads are kept. The only type that knows a path or a file name.
///
///     <Application Support>/downloads/<owner>/manifest.json
///     <Application Support>/downloads/<owner>/audio/<songId>.<ext>
///     <Application Support>/downloads/<owner>/art/<hash of the cover's address>.jpg
///
/// `owner` is the hash of a server and an account on it. Two accounts on one phone never see each
/// other's songs, and a folder name says nothing about either. Not in iCloud backups: it can all be
/// fetched again, and runs to gigabytes.
public final class DownloadStore {
    public let owner: String
    public let root: URL
    public private(set) var manifest: DownloadManifest

    /// Filenames currently present under `root/art/`, populated once at init and kept in sync on
    /// `takeArt`, `discard`, and `removeAll` so cover lookups never stat disk.
    private var presentArtFiles: Set<String>
    /// Cached SHA-256 filenames (`<hash>.jpg`) keyed by cover URL so repeated lookups avoid hashing.
    private var artNameCache: [String: String] = [:]

    public init(parent: URL, owner: String) {
        self.owner = owner
        root = parent.appendingPathComponent(Self.hash(owner), isDirectory: true)
        let stored = try? Data(contentsOf: root.appendingPathComponent("manifest.json"))
        manifest = stored.flatMap { try? JSONDecoder().decode(DownloadManifest.self, from: $0) }
            ?? DownloadManifest()
        let artDir = root.appendingPathComponent("art", isDirectory: true)
        presentArtFiles = Set((try? FileManager.default.contentsOfDirectory(atPath: artDir.path)) ?? [])
        // Believe the disk: a song whose file is gone is fetched again, not shown as playable.
        for song in manifest.songs.values where song.state == .ready && !exists(audioFile(song)) {
            manifest.lost(song: song.id)
        }
    }

    public static func parentForThisApp() -> URL? {
        guard var folder = FileManager.default
            .urls(for: .applicationSupportDirectory, in: .userDomainMask).first?
            .appendingPathComponent("downloads", isDirectory: true) else { return nil }
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try? folder.setResourceValues(values)
        return folder
    }

    /// Normalized `scheme://host[:port]` origin for an HTTP(S) URL, omitting default ports.
    public static func serverOrigin(of url: URL) -> String? {
        guard let scheme = url.scheme?.lowercased(), scheme == "https" || scheme == "http",
              let host = url.host?.lowercased(), !host.isEmpty else { return nil }
        var parts = URLComponents()
        parts.scheme = scheme
        parts.host = host
        let defaultPort = scheme == "https" ? 443 : 80
        if let port = url.port, port != defaultPort {
            parts.port = port
        }
        return parts.url?.absoluteString
    }

    /// Extracts and normalizes the `<origin>` prefix from an owner formatted as `<origin>|<userId>`.
    public static func ownerOrigin(of owner: String) -> String? {
        guard let separator = owner.firstIndex(of: "|") else { return nil }
        let prefix = String(owner[..<separator])
        guard let url = URL(string: prefix),
              let components = URLComponents(url: url, resolvingAgainstBaseURL: false),
              components.path.isEmpty || components.path == "/",
              components.query == nil,
              components.fragment == nil,
              components.user == nil,
              components.password == nil else { return nil }
        return serverOrigin(of: url)
    }

    /// Whether `owner`'s origin prefix matches the HTTP(S) origin of `serverURL`.
    public static func owner(_ owner: String, matchesServerOrigin serverURL: URL?) -> Bool {
        guard let serverURL,
              let expected = serverOrigin(of: serverURL),
              let actual = ownerOrigin(of: owner) else { return false }
        return actual == expected
    }

    public func audioFile(_ song: DownloadSong) -> URL {
        root.appendingPathComponent("audio", isDirectory: true).appendingPathComponent(song.fileName)
    }

    public func artFile(_ cover: String) -> URL {
        root.appendingPathComponent("art", isDirectory: true).appendingPathComponent(cachedArtName(for: cover))
    }

    /// The downloaded file behind a track's stream address, or nil when it has to be streamed.
    public func localAudio(for url: String) -> URL? {
        guard let song = manifest.songs.values.first(where: { $0.url == url && $0.state == .ready })
        else { return nil }
        return audioFile(song)
    }

    public func localArt(for cover: String) -> URL? {
        let name = cachedArtName(for: cover)
        guard presentArtFiles.contains(name) else { return nil }
        return root.appendingPathComponent("art", isDirectory: true).appendingPathComponent(name)
    }

    /// The covers the manifest names that are not here yet.
    public func missingArt() -> Set<String> {
        namedArt().filter { !presentArtFiles.contains(cachedArtName(for: $0)) }
    }

    /// Builds an immutable snapshot for O(1) main-thread reads without touching disk or recomputing hashes.
    public func snapshot(waitsForWifi: Bool = false) -> DownloadSnapshot {
        let allSongs = Array(manifest.songs.values)
        var readyAudioByURL: [String: URL] = [:]
        var artByCoverURL: [String: URL] = [:]
        var readyBytes: Int64 = 0
        let audioDir = root.appendingPathComponent("audio", isDirectory: true)
        let artDir = root.appendingPathComponent("art", isDirectory: true)

        for song in allSongs {
            if song.state == .ready {
                readyBytes += song.bytes
                if readyAudioByURL[song.url] == nil {
                    readyAudioByURL[song.url] = audioDir.appendingPathComponent(song.fileName)
                }
            }
            if let cover = song.artwork, artByCoverURL[cover] == nil {
                let name = cachedArtName(for: cover)
                if presentArtFiles.contains(name) {
                    artByCoverURL[cover] = artDir.appendingPathComponent(name)
                }
            }
        }
        for collection in manifest.collections {
            if let cover = collection.artwork, artByCoverURL[cover] == nil {
                let name = cachedArtName(for: cover)
                if presentArtFiles.contains(name) {
                    artByCoverURL[cover] = artDir.appendingPathComponent(name)
                }
            }
        }

        return DownloadSnapshot(
            owner: owner,
            songs: allSongs,
            collections: manifest.collections,
            readyBytes: readyBytes,
            waitsForWifi: waitsForWifi,
            readyAudioByURL: readyAudioByURL,
            artByCoverURL: artByCoverURL,
            hasReadySongs: !readyAudioByURL.isEmpty
        )
    }

    // MARK: - Writing

    public func keep(_ collection: DownloadCollection, songs: [DownloadSong], appending: Bool) {
        discard(manifest.keep(collection, songs: songs, appending: appending))
    }

    public func remove(collection id: String) {
        discard(manifest.remove(collection: id))
    }

    public func remove(song id: Int) {
        discard(manifest.remove(song: id))
    }

    /// Take the file a transfer left at `temporary`. Throws when the disk refuses it.
    public func take(_ temporary: URL, song id: Int, from url: String) throws {
        guard let song = manifest.songs[id], song.url == url else { return }
        let file = audioFile(song)
        try move(temporary, to: file)
        let size = try file.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0
        manifest.arrived(song: id, from: url, bytes: Int64(size))
        save()
    }

    public func takeArt(_ temporary: URL, cover: String) throws {
        guard namedArt().contains(cover) else { return }
        let name = cachedArtName(for: cover)
        let destination = root.appendingPathComponent("art", isDirectory: true).appendingPathComponent(name)
        try move(temporary, to: destination)
        presentArtFiles.insert(name)
    }

    public func failed(song id: Int, from url: String, because failure: DownloadSong.Failure) {
        manifest.failed(song: id, from: url, because: failure)
        save()
    }

    @discardableResult
    public func retryFailed(only reason: DownloadSong.Failure? = nil) -> Int {
        let count = manifest.retryFailed(only: reason)
        if count > 0 { save() }
        return count
    }

    public func removeAll() {
        manifest = DownloadManifest()
        presentArtFiles.removeAll()
        artNameCache.removeAll()
        try? FileManager.default.removeItem(at: root)
    }

    // MARK: - Helpers

    private func cachedArtName(for cover: String) -> String {
        if let cached = artNameCache[cover] {
            return cached
        }
        let name = Self.artName(cover)
        artNameCache[cover] = name
        return name
    }

    private func namedArt() -> Set<String> {
        Set(manifest.songs.values.compactMap(\.artwork) + manifest.collections.compactMap(\.artwork))
    }

    /// The manifest is written before a file goes: one that names a missing file would be fetched
    /// again, and a file no manifest names would never be found.
    private func discard(_ files: [String]) {
        save()
        let kept = Set(manifest.songs.values.filter { $0.state == .ready }.map(\.fileName))
        let audio = root.appendingPathComponent("audio", isDirectory: true)
        for file in files where !kept.contains(file) {
            try? FileManager.default.removeItem(at: audio.appendingPathComponent(file))
        }
        let named = Set(namedArt().map(cachedArtName(for:)))
        let art = root.appendingPathComponent("art", isDirectory: true)
        let obsoleteArt = presentArtFiles.subtracting(named)
        for file in obsoleteArt {
            try? FileManager.default.removeItem(at: art.appendingPathComponent(file))
            presentArtFiles.remove(file)
        }
    }

    private func save() {
        guard let data = try? JSONEncoder().encode(manifest) else { return }
        try? FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try? data.write(to: root.appendingPathComponent("manifest.json"), options: .atomic)
    }

    private func move(_ from: URL, to file: URL) throws {
        try FileManager.default.createDirectory(
            at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? FileManager.default.removeItem(at: file)
        try FileManager.default.moveItem(at: from, to: file)
    }

    private func exists(_ file: URL) -> Bool {
        FileManager.default.fileExists(atPath: file.path)
    }

    /// Named .jpg whatever it holds (the server sends WebP): the web view's file handler goes by the
    /// extension, and an image is drawn by what is in it.
    private static func artName(_ cover: String) -> String { hash(cover) + ".jpg" }

    static func hash(_ text: String) -> String {
        SHA256.hash(data: Data(text.utf8)).map { String(format: "%02x", $0) }.joined()
    }
}
