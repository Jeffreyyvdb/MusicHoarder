import CryptoKit
import Foundation

/// An immutable point-in-time view of an account's downloads.
public struct DownloadSnapshot: Equatable, Sendable {
    public let owner: String?
    public let songs: [DownloadSong]
    public let collections: [DownloadCollection]
    public let readyBytes: Int64
    public let waitsForWifi: Bool
    public let metered: Bool
    public let artByCoverURL: [String: URL]
    public let version: Int

    public static func empty(version: Int) -> DownloadSnapshot {
        DownloadSnapshot(
            owner: nil,
            songs: [],
            collections: [],
            readyBytes: 0,
            waitsForWifi: false,
            artByCoverURL: [:],
            version: version,
            metered: false
        )
    }

    public init(
        owner: String?,
        songs: [DownloadSong],
        collections: [DownloadCollection],
        readyBytes: Int64,
        waitsForWifi: Bool,
        artByCoverURL: [String: URL],
        version: Int = 0,
        metered: Bool = false
    ) {
        self.owner = owner
        self.songs = songs
        self.collections = collections
        self.readyBytes = readyBytes
        self.waitsForWifi = waitsForWifi
        self.metered = metered
        self.artByCoverURL = artByCoverURL
        self.version = version
    }

    /// Whether this snapshot's owner belongs to the same HTTP(S) origin as `serverURL`.
    public func belongs(toServerOrigin serverURL: URL?) -> Bool {
        guard let owner else { return false }
        return DownloadStore.owner(owner, matchesServerOrigin: serverURL)
    }
}

/// Lightweight lookup tables copied on structural store changes without materializing
/// `Array(manifest.songs.values)`.
public struct DownloadLookupIndex: Equatable, Sendable {
    public let owner: String
    public let readyAudioByURL: [String: URL]
    public let artByCoverURL: [String: URL]
}

/// Where one account's downloads are kept. The only type that knows a path or a file name.
///
///     <Application Support>/downloads/<owner>/manifest.json
///     <Application Support>/downloads/<owner>/audio/<songId>.<ext>
///     <Application Support>/downloads/<owner>/art/<hash of the cover's address>.jpg
///     <Application Support>/downloads/<owner>/library.json
///     <Application Support>/downloads/<owner>/media/<songId>.<lyrics.json|video.json|mp4>
///
/// `owner` is the hash of a server and an account on it. Two accounts on one phone never see each
/// other's songs, and a folder name says nothing about either. Not in iCloud backups: it can all be
/// fetched again, and runs to gigabytes.
public final class DownloadStore {
    public typealias ManifestWriter = (_ data: Data, _ url: URL, _ atomic: Bool) throws -> Void

    public static let defaultManifestWriter: ManifestWriter = { data, url, atomic in
        try data.write(to: url, options: atomic ? .atomic : [])
    }

    /// Every write is the whole manifest, so finished songs wait for each other. A kill before the
    /// write loses none of them: `init` finds their audio files.
    public static let defaultFlushThreshold = 500
    /// A failure is nowhere but in the manifest, so it waits for fewer changes.
    static let failureFlushThreshold = 25

    public let owner: String
    public let root: URL
    public private(set) var manifest: DownloadManifest
    public private(set) var dirtyMutationCount = 0
    public var isDirty: Bool { dirtyMutationCount > 0 }
    /// Whether a kill now would lose a failed song's state.
    public private(set) var hasUnsavedFailure = false

    internal private(set) var manifestWriteCount = 0

    private let audioDir: URL
    private let artDir: URL
    public internal(set) var offlineAccessRevoked = false
    lazy var presentMediaFiles: Set<String> = Set(
        (try? FileManager.default.contentsOfDirectory(atPath: root.appendingPathComponent("media").path)) ?? []
    )

    /// Filenames currently present under `root/art/`, populated once at init and kept in sync on
    /// `takeArt`, `discard`, and `removeAll` so cover lookups never stat disk.
    private var presentArtFiles: Set<String>
    /// Cached SHA-256 filenames (`<hash>.jpg`) keyed by cover URL so repeated lookups avoid hashing.
    private var artNameCache: [String: String] = [:]

    /// Incrementally maintained snapshot indices updated in O(1) on transfer completions and
    /// rebuilt only on structural mutations (`init`, `keep`, `remove`, `removeAll`).
    private var readyAudioByURL: [String: URL] = [:]
    private var artByCoverURL: [String: URL] = [:]
    public private(set) var readyBytes: Int64 = 0
    private var namedArt: Set<String> = []

    private let manifestWriter: ManifestWriter

    public init(
        parent: URL,
        owner: String,
        manifestWriter: @escaping ManifestWriter = DownloadStore.defaultManifestWriter
    ) {
        self.manifestWriter = manifestWriter
        self.owner = owner
        root = parent.appendingPathComponent(Self.hash(owner), isDirectory: true)
        audioDir = root.appendingPathComponent("audio", isDirectory: true)
        artDir = root.appendingPathComponent("art", isDirectory: true)
        let stored = try? Data(contentsOf: root.appendingPathComponent("manifest.json"))
        manifest = stored.flatMap { try? JSONDecoder().decode(DownloadManifest.self, from: $0) }
            ?? DownloadManifest()
        presentArtFiles = Set((try? FileManager.default.contentsOfDirectory(atPath: artDir.path)) ?? [])
        // Believe the disk: a ready song whose file is gone is fetched again, and a waiting song
        // whose audio file already landed before an unflushed crash is promoted to ready.
        var reconciled = false
        for song in Array(manifest.songs.values) {
            let file = audioDir.appendingPathComponent(song.fileName)
            if song.state == .ready && !exists(file) {
                manifest.lost(song: song.id)
                reconciled = true
            } else if song.state == .waiting && exists(file),
                      let values = try? file.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey, .contentModificationDateKey]),
                      values.isRegularFile == true,
                      let size = values.fileSize, size > 0 {
                manifest.arrived(
                    song: song.id, from: song.address, bytes: Int64(size),
                    now: Self.modificationTimeMs(values)
                )
                reconciled = true
            }
        }
        if reconciled {
            dirtyMutationCount = 1
        }
        rebuildIndices()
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

    /// Deletes everything kept for `owner`, whose store must not be open. Safe to run again.
    public static func remove(owner: String, parent: URL) throws {
        let root = parent.appendingPathComponent(hash(owner), isDirectory: true)
        guard FileManager.default.fileExists(atPath: root.path) else { return }
        try FileManager.default.removeItem(at: root)
    }

    /// Normalized `scheme://host[:port]` origin for an HTTP(S) URL, omitting default ports.
    public static func serverOrigin(of url: URL) -> String? {
        guard let scheme = url.scheme?.lowercased(), scheme == "https" || scheme == "http",
              let host = url.host?.lowercased(), !host.isEmpty else { return nil }
        var parts = URLComponents()
        parts.scheme = scheme
        // `URL.host` gives an IPv6 address without the brackets that `URLComponents` needs.
        parts.host = host.contains(":") ? "[\(host)]" : host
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
        audioDir.appendingPathComponent(song.fileName)
    }

    public func artFile(_ cover: String) -> URL {
        artDir.appendingPathComponent(cachedArtName(for: cover))
    }

    /// The downloaded file behind a track's stream address, or nil when it has to be streamed.
    public func localAudio(for url: String) -> URL? {
        readyAudioByURL[url]
    }

    public func localArt(for cover: String) -> URL? {
        let name = cachedArtName(for: cover)
        guard presentArtFiles.contains(name) else { return nil }
        return artDir.appendingPathComponent(name)
    }

    /// The covers the manifest names that are not here yet.
    public func missingArt() -> Set<String> {
        namedArt.filter { artByCoverURL[$0] == nil }
    }

    /// Returns the current lookup maps without materializing `Array(manifest.songs.values)`.
    public func lookupIndex() -> DownloadLookupIndex {
        DownloadLookupIndex(
            owner: owner,
            readyAudioByURL: readyAudioByURL,
            artByCoverURL: artByCoverURL
        )
    }

    /// Builds an immutable snapshot without scanning songs/collections
    /// to rebuild lookup maps, touching disk, or recomputing hashes.
    public func snapshot(waitsForWifi: Bool = false, version: Int = 0, metered: Bool = false) -> DownloadSnapshot {
        DownloadSnapshot(
            owner: owner,
            songs: Array(manifest.songs.values),
            collections: manifest.collections,
            readyBytes: readyBytes,
            waitsForWifi: waitsForWifi,
            artByCoverURL: artByCoverURL,
            version: version,
            metered: metered
        )
    }

    // MARK: - Writing

    public func keep(_ collection: DownloadCollection, songs: [DownloadSong], appending: Bool,
                     now: Int64 = DownloadManifest.nowMs()) throws {
        try discard(manifest.keep(collection, songs: songs, appending: appending, now: now))
    }

    public func remove(collection id: String) throws {
        try discard(manifest.remove(collection: id))
    }

    public func remove(song id: Int) throws {
        try discard(manifest.remove(song: id))
    }

    /// Updates `lastUsedAt` for the downloaded track matching `url`.
    @discardableResult
    public func touch(url: String, at now: Int64 = DownloadManifest.nowMs()) throws -> Bool {
        guard manifest.touch(url: url, at: now) else { return false }
        try markDirty()
        return true
    }

    /// Evicts least-recently-used ready songs until `readyBytes <= capBytes`, skipping any song in
    /// `protectedSongIds` or matching `protectedURL`. Returns the evicted song IDs.
    @discardableResult
    public func evictLRU(
        capBytes: Int64,
        protectedSongIds: Set<Int> = [],
        protectedURL: String? = nil
    ) throws -> [Int] {
        guard capBytes > 0, readyBytes > capBytes else { return [] }
        let candidates = manifest.songs.values
            .filter { $0.state == .ready && !protectedSongIds.contains($0.id) && $0.url != protectedURL }
            .sorted { lhs, rhs in
                if lhs.lastUsedAt != rhs.lastUsedAt { return lhs.lastUsedAt < rhs.lastUsedAt }
                return lhs.id < rhs.id
            }
        var projectedBytes = readyBytes
        var evictedIds: [Int] = []
        var obsolete: [String] = []
        for song in candidates {
            guard projectedBytes > capBytes else { break }
            obsolete.append(contentsOf: manifest.remove(song: song.id))
            evictedIds.append(song.id)
            projectedBytes -= song.bytes
        }
        guard !evictedIds.isEmpty else { return [] }
        try discard(obsolete)
        return evictedIds
    }

    /// Take the file a transfer left at `temporary`. Throws when the disk refuses it.
    public func take(_ temporary: URL, song id: Int, from url: String) throws {
        guard let song = manifest.songs[id], song.address == url else { return }
        let previousBytes = song.state == .ready ? song.bytes : 0
        let file = audioFile(song)
        try move(temporary, to: file)
        let values = try file.resourceValues(forKeys: [.fileSizeKey, .contentModificationDateKey])
        let size = Int64(values.fileSize ?? 0)
        manifest.arrived(song: id, from: url, bytes: size, now: Self.modificationTimeMs(values))
        readyBytes += size - previousBytes
        if readyAudioByURL[song.url] == nil {
            readyAudioByURL[song.url] = file
        }
        try markDirty()
    }

    // The file survives a crash before the batched manifest write, so both paths can recover its timestamp.
    private static func modificationTimeMs(_ values: URLResourceValues) -> Int64 {
        Int64((values.contentModificationDate?.timeIntervalSince1970 ?? 0) * 1000)
    }

    public func takeArt(_ temporary: URL, cover: String) throws {
        guard namedArt.contains(cover) else { return }
        let name = cachedArtName(for: cover)
        let destination = artDir.appendingPathComponent(name)
        try move(temporary, to: destination)
        presentArtFiles.insert(name)
        artByCoverURL[cover] = destination
    }

    public func failed(song id: Int, from url: String, because failure: DownloadSong.Failure) throws {
        guard let song = manifest.songs[id], song.address == url, song.state == .waiting else { return }
        manifest.failed(song: id, from: url, because: failure)
        hasUnsavedFailure = true
        try markDirty()
    }

    @discardableResult
    public func failAllWaiting(because failure: DownloadSong.Failure) throws -> Int {
        let count = manifest.failAllWaiting(because: failure)
        if count > 0 { try save() }
        return count
    }

    @discardableResult
    public func retryFailed(only reason: DownloadSong.Failure? = nil) throws -> Int {
        let count = manifest.retryFailed(only: reason)
        if count > 0 { try save() }
        return count
    }

    /// `wanted` says how some of the failed songs are asked for now; the others go as they were.
    public func retryFailed(as wanted: [DownloadSong]) throws {
        manifest.askAgain(wanted)
        manifest.retryFailed()
        rebuildIndices()
        try save()
    }

    /// Persists pending per-song transfer updates to `manifest.json` if dirty.
    @discardableResult
    public func flushIfNeeded() throws -> Bool {
        guard isDirty else { return false }
        try save()
        return true
    }

    public func removeAll() throws {
        manifest = DownloadManifest()
        presentArtFiles.removeAll()
        artNameCache.removeAll()
        readyAudioByURL.removeAll()
        artByCoverURL.removeAll()
        namedArt.removeAll()
        readyBytes = 0
        dirtyMutationCount = 0
        hasUnsavedFailure = false
        // Removing downloads leaves the account's library snapshot until explicit sign-out.
        try removeOfflineMedia()
        for item in [audioDir, artDir, root.appendingPathComponent("manifest.json")] where exists(item) {
            try FileManager.default.removeItem(at: item)
        }
    }

    /// Returns `true` only for actual storage-exhaustion errors (`NSFileWriteOutOfSpaceError` or
    /// `POSIXError.ENOSPC`), including when wrapped via `NSUnderlyingErrorKey`.
    public static func isOutOfSpaceError(_ error: Error) -> Bool {
        var current: NSError? = error as NSError
        var depth = 0
        while let nsError = current, depth < 8 {
            if nsError.domain == NSCocoaErrorDomain && nsError.code == NSFileWriteOutOfSpaceError {
                return true
            }
            if nsError.domain == NSPOSIXErrorDomain && nsError.code == Int(ENOSPC) {
                return true
            }
            current = nsError.userInfo[NSUnderlyingErrorKey] as? NSError
            depth += 1
        }
        return false
    }

    // MARK: - Helpers

    private func rebuildIndices() {
        readyAudioByURL.removeAll(keepingCapacity: true)
        artByCoverURL.removeAll(keepingCapacity: true)
        namedArt.removeAll(keepingCapacity: true)
        readyBytes = 0

        for song in manifest.songs.values {
            if song.state == .ready {
                readyBytes += song.bytes
                if readyAudioByURL[song.url] == nil {
                    readyAudioByURL[song.url] = audioDir.appendingPathComponent(song.fileName)
                }
            }
        }
        for cover in manifest.songs.values.compactMap(\.artwork) + manifest.collections.compactMap(\.artwork) {
            if namedArt.insert(cover).inserted {
                artByCoverURL[cover] = localArt(for: cover)
            }
        }
    }

    private func cachedArtName(for cover: String) -> String {
        if let cached = artNameCache[cover] {
            return cached
        }
        let name = Self.artName(cover)
        artNameCache[cover] = name
        return name
    }

    /// Unreferenced audio and artwork files are removed before writing `manifest.json` so disk
    /// space is reclaimed before the atomic manifest write executes when storage is full.
    private func discard(_ files: [String]) throws {
        let kept = Set(manifest.songs.values.filter { $0.state == .ready }.map(\.fileName))
        for file in files where !kept.contains(file) {
            try? FileManager.default.removeItem(at: audioDir.appendingPathComponent(file))
            if let id = file.split(separator: ".").first.flatMap({ Int($0) }) {
                discardMedia(song: id)
            }
        }
        rebuildIndices()
        let named = Set(namedArt.map(cachedArtName(for:)))
        let obsoleteArt = presentArtFiles.subtracting(named)
        for file in obsoleteArt {
            try? FileManager.default.removeItem(at: artDir.appendingPathComponent(file))
            presentArtFiles.remove(file)
        }
        try save()
    }

    private func markDirty() throws {
        dirtyMutationCount += 1
        let limit = hasUnsavedFailure ? min(Self.defaultFlushThreshold, Self.failureFlushThreshold) : Self.defaultFlushThreshold
        if dirtyMutationCount >= limit {
            try save()
        }
    }

    private func save() throws {
        let data = try JSONEncoder().encode(manifest)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        let manifestURL = root.appendingPathComponent("manifest.json")
        do {
            try manifestWriter(data, manifestURL, true)
        } catch {
            guard Self.isOutOfSpaceError(error),
                  let existingSize = existingFileSize(at: manifestURL),
                  data.count <= existingSize else {
                throw error
            }
            try manifestWriter(data, manifestURL, false)
        }
        manifestWriteCount += 1
        dirtyMutationCount = 0
        hasUnsavedFailure = false
    }

    private func existingFileSize(at url: URL) -> Int? {
        guard let attributes = try? FileManager.default.attributesOfItem(atPath: url.path),
              let size = attributes[.size] as? NSNumber else {
            return nil
        }
        return size.intValue
    }

    func move(_ from: URL, to file: URL) throws {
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
