import CryptoKit
import Foundation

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

    public init(parent: URL, owner: String) {
        self.owner = owner
        root = parent.appendingPathComponent(Self.hash(owner), isDirectory: true)
        let stored = try? Data(contentsOf: root.appendingPathComponent("manifest.json"))
        manifest = stored.flatMap { try? JSONDecoder().decode(DownloadManifest.self, from: $0) }
            ?? DownloadManifest()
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

    public func audioFile(_ song: DownloadSong) -> URL {
        root.appendingPathComponent("audio", isDirectory: true).appendingPathComponent(song.fileName)
    }

    public func artFile(_ cover: String) -> URL {
        root.appendingPathComponent("art", isDirectory: true).appendingPathComponent(Self.artName(cover))
    }

    /// The downloaded file behind a track's stream address, or nil when it has to be streamed.
    public func localAudio(for url: String) -> URL? {
        guard let song = manifest.songs.values.first(where: { $0.url == url && $0.state == .ready })
        else { return nil }
        let file = audioFile(song)
        return exists(file) ? file : nil
    }

    public func localArt(for cover: String) -> URL? {
        let file = artFile(cover)
        return exists(file) ? file : nil
    }

    /// The covers the manifest names that are not here yet.
    public func missingArt() -> Set<String> {
        namedArt().filter { !exists(artFile($0)) }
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
        try move(temporary, to: artFile(cover))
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
        try? FileManager.default.removeItem(at: root)
    }

    // MARK: - Helpers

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
        let named = Set(namedArt().map(Self.artName))
        let art = root.appendingPathComponent("art", isDirectory: true)
        for file in (try? FileManager.default.contentsOfDirectory(atPath: art.path)) ?? []
        where !named.contains(file) {
            try? FileManager.default.removeItem(at: art.appendingPathComponent(file))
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
