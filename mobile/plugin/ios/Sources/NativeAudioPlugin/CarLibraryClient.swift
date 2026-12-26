import Foundation
import OfflineMusic
import UIKit
import WebKit

/// A track item displayed in CarPlay browse lists and queued for native playback.
public struct CarTrack: Equatable, Sendable {
    public let songId: Int
    public let title: String
    public let artist: String
    public let album: String
    public let streamURL: URL
    public let artworkURL: URL?

    public init(
        songId: Int,
        title: String,
        artist: String,
        album: String,
        streamURL: URL,
        artworkURL: URL?
    ) {
        self.songId = songId
        self.title = title
        self.artist = artist
        self.album = album
        self.streamURL = streamURL
        self.artworkURL = artworkURL
    }
}

/// A browsable collection (playlist, album, or downloaded collection) in CarPlay.
public struct CarCollection: Equatable, Sendable {
    public enum Kind: String, Sendable {
        case playlist
        case album
        case download
    }

    public let id: String
    public let kind: Kind
    public let title: String
    public let subtitle: String
    public let artworkURL: URL?
    public let songIds: [Int]
    public let isOffline: Bool

    public init(
        id: String,
        kind: Kind,
        title: String,
        subtitle: String,
        artworkURL: URL?,
        songIds: [Int],
        isOffline: Bool
    ) {
        self.id = id
        self.kind = kind
        self.title = title
        self.subtitle = subtitle
        self.artworkURL = artworkURL
        self.songIds = songIds
        self.isOffline = isOffline
    }
}

/// Outcome of a hybrid CarPlay library fetch (authenticated REST with offline fallback).
public enum CarLibraryStatus: Equatable, Sendable {
    case online
    case offlineFallback
    case signedOut
    case noServer
    case empty
}

public struct CarTrackListResult: Sendable {
    public let status: CarLibraryStatus
    public let tracks: [CarTrack]
    public let emptyTitle: String?
    public let emptySubtitle: String?
}

public struct CarCollectionListResult: Sendable {
    public let status: CarLibraryStatus
    public let collections: [CarCollection]
    public let emptyTitle: String?
    public let emptySubtitle: String?
}

/// Lightweight native REST client for CarPlay with automatic offline fallback to `DownloadCenter`.
///
/// Reuses existing WebView session cookies from `WKWebsiteDataStore.default().httpCookieStore`
/// (filtered by origin and secure-scheme rules via `AudioEngine.cookies(_:for:)`) and runs all
/// network and disk work off the main thread.
///
/// NOTE: Intentionally has no `@objc(...)` annotation so Capacitor plugin discovery is unaffected.
public final class CarLibraryClient {
    public static let shared = CarLibraryClient()
    public static let downloadsChangedNotification = DownloadCenter.filesChanged

    private static let songCacheTTL: TimeInterval = 60

    private let workQueue = DispatchQueue(label: "com.musichoarder.carplay.library", qos: .userInitiated)
    private let session: URLSession
    private let artworkCache = NSCache<NSURL, UIImage>()

    // Guarded by `workQueue`.
    private var cachedSongsOrigin: String?
    private var cachedSongsAt: Date = .distantPast
    private var cachedSongsById: [Int: CarTrack] = [:]

    private init() {
        let config = URLSessionConfiguration.ephemeral
        config.httpShouldSetCookies = false
        config.httpCookieAcceptPolicy = .never
        config.timeoutIntervalForRequest = 10
        config.timeoutIntervalForResource = 15
        self.session = URLSession(configuration: config)
        self.artworkCache.countLimit = 80
    }

    // MARK: - Public Browse API (completions always called on DispatchQueue.main)

    public func fetchRecentlyPlayed(completion: @escaping (CarTrackListResult) -> Void) {
        guard let origin = configuredOrigin() else {
            DispatchQueue.main.async { completion(self.noServerTrackResult()) }
            return
        }
        fetchCookies { cookies in
            self.workQueue.async {
                let outcome = self.requestJSON(
                    path: "/api/listening/stats?range=4w",
                    origin: origin,
                    cookies: cookies
                )
                switch outcome {
                case .success(let object):
                    let recent = (object["recent"] as? [[String: Any]]) ?? []
                    var seen = Set<Int>()
                    var tracks: [CarTrack] = []
                    for row in recent {
                        guard let songId = Self.intValue(row["songId"]), songId > 0,
                              seen.insert(songId).inserted,
                              let streamURL = Self.streamURL(origin: origin, songId: songId)
                        else { continue }
                        let title = Self.nonEmpty(row["title"]) ?? "Track \(songId)"
                        let artist = Self.nonEmpty(row["artist"]) ?? "Unknown Artist"
                        let album = Self.nonEmpty(row["album"]) ?? ""
                        let artworkURL = Self.coverURL(origin: origin, songId: songId, version: nil)
                        tracks.append(CarTrack(
                            songId: songId,
                            title: title,
                            artist: artist,
                            album: album,
                            streamURL: streamURL,
                            artworkURL: artworkURL
                        ))
                        if tracks.count >= 50 { break }
                    }
                    let result = CarTrackListResult(
                        status: tracks.isEmpty ? .empty : .online,
                        tracks: tracks,
                        emptyTitle: tracks.isEmpty ? "No Recent Plays" : nil,
                        emptySubtitle: tracks.isEmpty ? "Play songs in MusicHoarder to see them here." : nil
                    )
                    DispatchQueue.main.async { completion(result) }

                case .unauthorized:
                    self.offlineTracksFallback(signedOut: true) { result in
                        DispatchQueue.main.async { completion(result) }
                    }

                case .offline:
                    self.offlineTracksFallback(signedOut: false) { result in
                        DispatchQueue.main.async { completion(result) }
                    }
                }
            }
        }
    }

    public func fetchPlaylists(completion: @escaping (CarCollectionListResult) -> Void) {
        guard let origin = configuredOrigin() else {
            DispatchQueue.main.async { completion(self.noServerCollectionResult()) }
            return
        }
        fetchCookies { cookies in
            self.workQueue.async {
                let outcome = self.requestJSON(
                    path: "/api/playlists",
                    origin: origin,
                    cookies: cookies
                )
                switch outcome {
                case .success(let object):
                    let rows = (object["playlists"] as? [[String: Any]]) ?? []
                    let collections: [CarCollection] = rows.compactMap { row in
                        guard let id = Self.nonEmpty(row["id"]) else { return nil }
                        let name = Self.nonEmpty(row["name"]) ?? "Playlist"
                        let songIds = Self.intArray(row["songIds"])
                        let subtitle = songIds.count == 1 ? "1 track" : "\(songIds.count) tracks"
                        let coverRaw = Self.nonEmpty(row["coverUrl"])
                        let artworkURL = Self.resolveURL(origin: origin, raw: coverRaw)
                            ?? songIds.first.flatMap { Self.coverURL(origin: origin, songId: $0, version: nil) }
                        return CarCollection(
                            id: id,
                            kind: .playlist,
                            title: name,
                            subtitle: subtitle,
                            artworkURL: artworkURL,
                            songIds: songIds,
                            isOffline: false
                        )
                    }
                    let result = CarCollectionListResult(
                        status: collections.isEmpty ? .empty : .online,
                        collections: collections,
                        emptyTitle: collections.isEmpty ? "No Playlists" : nil,
                        emptySubtitle: collections.isEmpty ? "Create a playlist in MusicHoarder to browse it here." : nil
                    )
                    DispatchQueue.main.async { completion(result) }

                case .unauthorized:
                    self.offlineCollectionsFallback(kind: .playlist, signedOut: true) { result in
                        DispatchQueue.main.async { completion(result) }
                    }

                case .offline:
                    self.offlineCollectionsFallback(kind: .playlist, signedOut: false) { result in
                        DispatchQueue.main.async { completion(result) }
                    }
                }
            }
        }
    }

    public func fetchAlbums(completion: @escaping (CarCollectionListResult) -> Void) {
        guard let origin = configuredOrigin() else {
            DispatchQueue.main.async { completion(self.noServerCollectionResult()) }
            return
        }
        fetchCookies { cookies in
            self.workQueue.async {
                let outcome = self.requestJSON(
                    path: "/api/albums?builtOnly=true&merge=true",
                    origin: origin,
                    cookies: cookies
                )
                switch outcome {
                case .success(let object):
                    let rows = (object["albums"] as? [[String: Any]]) ?? []
                    let collections: [CarCollection] = rows.compactMap { row in
                        guard let key = Self.nonEmpty(row["key"]) else { return nil }
                        let title = Self.nonEmpty(row["title"]) ?? "Unknown Album"
                        let artist = Self.nonEmpty(row["artist"]) ?? "Unknown Artist"
                        let trackIds = Self.intArray(row["trackIds"])
                        let coverSongId = Self.intValue(row["coverSongId"]) ?? trackIds.first
                        let artworkURL = coverSongId.flatMap { Self.coverURL(origin: origin, songId: $0, version: nil) }
                        return CarCollection(
                            id: key,
                            kind: .album,
                            title: title,
                            subtitle: artist,
                            artworkURL: artworkURL,
                            songIds: trackIds,
                            isOffline: false
                        )
                    }
                    let result = CarCollectionListResult(
                        status: collections.isEmpty ? .empty : .online,
                        collections: collections,
                        emptyTitle: collections.isEmpty ? "No Albums" : nil,
                        emptySubtitle: collections.isEmpty ? "Your MusicHoarder library has no albums yet." : nil
                    )
                    DispatchQueue.main.async { completion(result) }

                case .unauthorized:
                    self.offlineCollectionsFallback(kind: .album, signedOut: true) { result in
                        DispatchQueue.main.async { completion(result) }
                    }

                case .offline:
                    self.offlineCollectionsFallback(kind: .album, signedOut: false) { result in
                        DispatchQueue.main.async { completion(result) }
                    }
                }
            }
        }
    }

    public func fetchDownloads(completion: @escaping (CarCollectionListResult) -> Void) {
        DownloadCenter.shared.library { snapshot in
            let readyById = Dictionary(
                uniqueKeysWithValues: snapshot.songs
                    .filter { $0.state == .ready }
                    .map { ($0.id, $0) }
            )
            var collections: [CarCollection] = snapshot.collections.compactMap { col in
                let readyIds = col.songIds.filter { readyById[$0] != nil }
                guard !readyIds.isEmpty else { return nil }
                let subtitle = col.subtitle.isEmpty
                    ? (readyIds.count == 1 ? "1 downloaded track" : "\(readyIds.count) downloaded tracks")
                    : col.subtitle
                let artworkURL = col.artwork.flatMap(URL.init(string:))
                    ?? readyIds.first.flatMap { readyById[$0]?.artwork.flatMap(URL.init(string:)) }
                return CarCollection(
                    id: col.id,
                    kind: .download,
                    title: col.title,
                    subtitle: subtitle,
                    artworkURL: artworkURL,
                    songIds: readyIds,
                    isOffline: true
                )
            }
            if collections.isEmpty, !readyById.isEmpty {
                let allIds = readyById.values.sorted { $0.title.localizedCaseInsensitiveCompare($1.title) == .orderedAscending }.map(\.id)
                collections = [
                    CarCollection(
                        id: "all-downloads",
                        kind: .download,
                        title: "Downloaded Songs",
                        subtitle: allIds.count == 1 ? "1 track" : "\(allIds.count) tracks",
                        artworkURL: allIds.first.flatMap { readyById[$0]?.artwork.flatMap(URL.init(string:)) },
                        songIds: allIds,
                        isOffline: true
                    )
                ]
            }
            let result = CarCollectionListResult(
                status: collections.isEmpty ? .empty : .offlineFallback,
                collections: collections,
                emptyTitle: collections.isEmpty ? "No Downloads" : nil,
                emptySubtitle: collections.isEmpty ? "Download albums or playlists in MusicHoarder for offline playback." : nil
            )
            DispatchQueue.main.async { completion(result) }
        }
    }

    public func fetchTracks(for collection: CarCollection, completion: @escaping (CarTrackListResult) -> Void) {
        if collection.isOffline || collection.kind == .download {
            fetchOfflineTracks(songIds: collection.songIds) { tracks in
                let result = CarTrackListResult(
                    status: tracks.isEmpty ? .empty : .offlineFallback,
                    tracks: tracks,
                    emptyTitle: tracks.isEmpty ? "No Downloaded Tracks" : nil,
                    emptySubtitle: tracks.isEmpty ? "Download this collection on your phone to play offline." : nil
                )
                DispatchQueue.main.async { completion(result) }
            }
            return
        }

        guard let origin = configuredOrigin() else {
            DispatchQueue.main.async { completion(self.noServerTrackResult()) }
            return
        }

        fetchCookies { cookies in
            self.workQueue.async {
                switch self.loadSongCatalog(origin: origin, cookies: cookies) {
                case .success(let byId):
                    let tracks: [CarTrack] = collection.songIds.compactMap { songId in
                        if let track = byId[songId] { return track }
                        guard let streamURL = Self.streamURL(origin: origin, songId: songId) else { return nil }
                        return CarTrack(
                            songId: songId,
                            title: "Track \(songId)",
                            artist: collection.subtitle,
                            album: collection.title,
                            streamURL: streamURL,
                            artworkURL: Self.coverURL(origin: origin, songId: songId, version: nil)
                        )
                    }
                    let result = CarTrackListResult(
                        status: tracks.isEmpty ? .empty : .online,
                        tracks: tracks,
                        emptyTitle: tracks.isEmpty ? "No Tracks" : nil,
                        emptySubtitle: tracks.isEmpty ? "This collection has no playable tracks." : nil
                    )
                    DispatchQueue.main.async { completion(result) }

                case .unauthorized:
                    self.fetchOfflineTracks(songIds: collection.songIds) { offline in
                        let result: CarTrackListResult
                        if offline.isEmpty {
                            result = self.signedOutTrackResult()
                        } else {
                            result = CarTrackListResult(
                                status: .offlineFallback,
                                tracks: offline,
                                emptyTitle: nil,
                                emptySubtitle: nil
                            )
                        }
                        DispatchQueue.main.async { completion(result) }
                    }

                case .offline:
                    self.fetchOfflineTracks(songIds: collection.songIds) { offline in
                        let result: CarTrackListResult
                        if offline.isEmpty {
                            result = self.offlineEmptyTrackResult()
                        } else {
                            result = CarTrackListResult(
                                status: .offlineFallback,
                                tracks: offline,
                                emptyTitle: nil,
                                emptySubtitle: nil
                            )
                        }
                        DispatchQueue.main.async { completion(result) }
                    }
                }
            }
        }
    }

    // MARK: - Playback & Artwork

    /// Starts native playback of `tracks` at `startIndex` via `AudioEngine.shared`, allowing
    /// cold-start playback without the Capacitor WebView and surviving phone UI dismissal.
    public func play(tracks: [CarTrack], startIndex: Int) {
        guard !tracks.isEmpty else { return }
        let engineTracks = tracks.map { track in
            Track(
                url: track.streamURL,
                title: track.title,
                artist: track.artist,
                album: track.album,
                artworkUrl: track.artworkURL,
                songId: track.songId,
                accountId: nil
            )
        }
        DispatchQueue.main.async {
            AudioEngine.shared.loadNativeQueue(engineTracks, startIndex: startIndex, autoplay: true)
        }
    }

    /// Loads artwork from cache, local offline downloads, or authenticated REST, never blocking main.
    public func loadArtwork(url: URL?, completion: @escaping (UIImage?) -> Void) {
        guard let url else {
            DispatchQueue.main.async { completion(nil) }
            return
        }
        if let cached = artworkCache.object(forKey: url as NSURL) {
            DispatchQueue.main.async { completion(cached) }
            return
        }
        if let local = DownloadCenter.shared.localArt(for: url) {
            workQueue.async {
                let image = UIImage(contentsOfFile: local.path)
                if let image {
                    self.artworkCache.setObject(image, forKey: url as NSURL)
                }
                DispatchQueue.main.async { completion(image) }
            }
            return
        }
        fetchCookies { cookies in
            var request = URLRequest(url: url)
            let headers = HTTPCookie.requestHeaderFields(with: AudioEngine.cookies(cookies, for: url))
            for (k, v) in headers { request.setValue(v, forHTTPHeaderField: k) }
            self.session.dataTask(with: request) { [weak self] data, response, _ in
                guard let self,
                      let http = response as? HTTPURLResponse,
                      (200..<300).contains(http.statusCode),
                      let data,
                      let image = UIImage(data: data) else {
                    DispatchQueue.main.async { completion(nil) }
                    return
                }
                self.artworkCache.setObject(image, forKey: url as NSURL)
                DispatchQueue.main.async { completion(image) }
            }.resume()
        }
    }

    // MARK: - Internal helpers

    private enum FetchOutcome<Value> {
        case success(Value)
        case unauthorized
        case offline
    }

    private func configuredOrigin() -> URL? {
        guard let raw = UserDefaults.standard.string(forKey: ShellServerPlugin.storageKey),
              let url = URL(string: raw),
              let scheme = url.scheme?.lowercased(),
              scheme == "https" || scheme == "http",
              url.host != nil else {
            return nil
        }
        var parts = URLComponents()
        parts.scheme = scheme
        parts.host = url.host
        parts.port = url.port
        return parts.url
    }

    private func fetchCookies(completion: @escaping ([HTTPCookie]) -> Void) {
        DispatchQueue.main.async {
            WKWebsiteDataStore.default().httpCookieStore.getAllCookies { cookies in
                completion(cookies)
            }
        }
    }

    private func requestJSON(
        path: String,
        origin: URL,
        cookies: [HTTPCookie]
    ) -> FetchOutcome<[String: Any]> {
        guard let url = URL(string: origin.absoluteString + path) else {
            return .offline
        }
        var request = URLRequest(url: url)
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        let headers = HTTPCookie.requestHeaderFields(with: AudioEngine.cookies(cookies, for: url))
        for (k, v) in headers { request.setValue(v, forHTTPHeaderField: k) }

        let semaphore = DispatchSemaphore(value: 0)
        var dataResult: Data?
        var responseResult: URLResponse?
        var errorResult: Error?

        session.dataTask(with: request) { data, response, error in
            dataResult = data
            responseResult = response
            errorResult = error
            semaphore.signal()
        }.resume()
        semaphore.wait()

        if errorResult != nil {
            return .offline
        }
        guard let http = responseResult as? HTTPURLResponse else {
            return .offline
        }
        if http.statusCode == 401 || http.statusCode == 403 {
            return .unauthorized
        }
        if let finalPath = http.url?.path.lowercased(),
           finalPath.contains("/login") || finalPath.contains("/auth/") {
            return .unauthorized
        }
        guard (200..<300).contains(http.statusCode),
              let data = dataResult,
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            return .offline
        }
        return .success(json)
    }

    private func loadSongCatalog(
        origin: URL,
        cookies: [HTTPCookie]
    ) -> FetchOutcome<[Int: CarTrack]> {
        let originKey = origin.absoluteString
        if cachedSongsOrigin == originKey,
           Date().timeIntervalSince(cachedSongsAt) < Self.songCacheTTL,
           !cachedSongsById.isEmpty {
            return .success(cachedSongsById)
        }
        switch requestJSON(path: "/songs", origin: origin, cookies: cookies) {
        case .success(let object):
            let rows = (object["songs"] as? [[String: Any]]) ?? []
            var byId: [Int: CarTrack] = [:]
            byId.reserveCapacity(rows.count)
            for row in rows {
                guard let id = Self.intValue(row["id"]), id > 0,
                      let streamURL = Self.streamURL(origin: origin, songId: id)
                else { continue }
                let title = Self.nonEmpty(row["title"]) ?? Self.nonEmpty(row["fileName"]) ?? "Track \(id)"
                let artist = Self.nonEmpty(row["artist"]) ?? "Unknown Artist"
                let album = Self.nonEmpty(row["album"]) ?? ""
                let hasCover = (row["hasCoverArt"] as? Bool) ?? true
                let coverVersion = Self.nonEmpty(row["coverVersion"])
                let artworkURL = hasCover ? Self.coverURL(origin: origin, songId: id, version: coverVersion) : nil
                byId[id] = CarTrack(
                    songId: id,
                    title: title,
                    artist: artist,
                    album: album,
                    streamURL: streamURL,
                    artworkURL: artworkURL
                )
            }
            cachedSongsOrigin = originKey
            cachedSongsAt = Date()
            cachedSongsById = byId
            return .success(byId)
        case .unauthorized:
            return .unauthorized
        case .offline:
            return .offline
        }
    }

    private func offlineTracksFallback(
        signedOut: Bool,
        completion: @escaping (CarTrackListResult) -> Void
    ) {
        DownloadCenter.shared.library { snapshot in
            let tracks = snapshot.songs
                .filter { $0.state == .ready }
                .compactMap(Self.carTrack(from:))
                .sorted { $0.title.localizedCaseInsensitiveCompare($1.title) == .orderedAscending }
            if !tracks.isEmpty {
                completion(CarTrackListResult(
                    status: .offlineFallback,
                    tracks: tracks,
                    emptyTitle: nil,
                    emptySubtitle: nil
                ))
            } else if signedOut {
                completion(self.signedOutTrackResult())
            } else {
                completion(self.offlineEmptyTrackResult())
            }
        }
    }

    private func offlineCollectionsFallback(
        kind: CarCollection.Kind,
        signedOut: Bool,
        completion: @escaping (CarCollectionListResult) -> Void
    ) {
        DownloadCenter.shared.library { snapshot in
            let readyById = Dictionary(
                uniqueKeysWithValues: snapshot.songs
                    .filter { $0.state == .ready }
                    .map { ($0.id, $0) }
            )
            let prefix = kind == .playlist ? "playlist:" : "album:"
            let filtered = snapshot.collections.filter { col in
                col.id.lowercased().hasPrefix(prefix) || !col.id.contains(":")
            }
            let source = filtered.isEmpty ? snapshot.collections : filtered
            let collections: [CarCollection] = source.compactMap { col in
                let readyIds = col.songIds.filter { readyById[$0] != nil }
                guard !readyIds.isEmpty else { return nil }
                let subtitle = col.subtitle.isEmpty
                    ? (readyIds.count == 1 ? "1 downloaded track" : "\(readyIds.count) downloaded tracks")
                    : col.subtitle
                let artworkURL = col.artwork.flatMap(URL.init(string:))
                    ?? readyIds.first.flatMap { readyById[$0]?.artwork.flatMap(URL.init(string:)) }
                return CarCollection(
                    id: col.id,
                    kind: .download,
                    title: col.title,
                    subtitle: subtitle,
                    artworkURL: artworkURL,
                    songIds: readyIds,
                    isOffline: true
                )
            }
            if !collections.isEmpty {
                completion(CarCollectionListResult(
                    status: .offlineFallback,
                    collections: collections,
                    emptyTitle: nil,
                    emptySubtitle: nil
                ))
            } else if signedOut {
                completion(self.signedOutCollectionResult())
            } else {
                completion(self.offlineEmptyCollectionResult())
            }
        }
    }

    private func fetchOfflineTracks(songIds: [Int], completion: @escaping ([CarTrack]) -> Void) {
        DownloadCenter.shared.library { snapshot in
            let readyById = Dictionary(
                uniqueKeysWithValues: snapshot.songs
                    .filter { $0.state == .ready }
                    .map { ($0.id, $0) }
            )
            let tracks = songIds.compactMap { id in
                readyById[id].flatMap(Self.carTrack(from:))
            }
            completion(tracks)
        }
    }

    private static func carTrack(from song: DownloadSong) -> CarTrack? {
        guard let streamURL = URL(string: song.url) else { return nil }
        return CarTrack(
            songId: song.id,
            title: song.title,
            artist: song.artist,
            album: song.album,
            streamURL: streamURL,
            artworkURL: song.artwork.flatMap(URL.init(string:))
        )
    }

    private func noServerTrackResult() -> CarTrackListResult {
        CarTrackListResult(
            status: .noServer,
            tracks: [],
            emptyTitle: "Not Connected",
            emptySubtitle: "Open MusicHoarder on your iPhone to connect to your server."
        )
    }

    private func noServerCollectionResult() -> CarCollectionListResult {
        CarCollectionListResult(
            status: .noServer,
            collections: [],
            emptyTitle: "Not Connected",
            emptySubtitle: "Open MusicHoarder on your iPhone to connect to your server."
        )
    }

    private func signedOutTrackResult() -> CarTrackListResult {
        CarTrackListResult(
            status: .signedOut,
            tracks: [],
            emptyTitle: "Sign In Required",
            emptySubtitle: "Open MusicHoarder on your iPhone to sign in."
        )
    }

    private func signedOutCollectionResult() -> CarCollectionListResult {
        CarCollectionListResult(
            status: .signedOut,
            collections: [],
            emptyTitle: "Sign In Required",
            emptySubtitle: "Open MusicHoarder on your iPhone to sign in."
        )
    }

    private func offlineEmptyTrackResult() -> CarTrackListResult {
        CarTrackListResult(
            status: .offlineFallback,
            tracks: [],
            emptyTitle: "Offline",
            emptySubtitle: "No downloaded music is available on this iPhone."
        )
    }

    private func offlineEmptyCollectionResult() -> CarCollectionListResult {
        CarCollectionListResult(
            status: .offlineFallback,
            collections: [],
            emptyTitle: "Offline",
            emptySubtitle: "No downloaded music is available on this iPhone."
        )
    }

    private static func streamURL(origin: URL, songId: Int) -> URL? {
        URL(string: "\(origin.absoluteString)/songs/\(songId)/stream")
    }

    private static func coverURL(origin: URL, songId: Int, version: String?) -> URL? {
        if let version, !version.isEmpty,
           let encoded = version.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) {
            return URL(string: "\(origin.absoluteString)/songs/\(songId)/cover?v=\(encoded)")
        }
        return URL(string: "\(origin.absoluteString)/songs/\(songId)/cover")
    }

    private static func resolveURL(origin: URL, raw: String?) -> URL? {
        guard let raw, !raw.isEmpty else { return nil }
        if raw.hasPrefix("http://") || raw.hasPrefix("https://") {
            return URL(string: raw)
        }
        let path = raw.hasPrefix("/") ? raw : "/\(raw)"
        return URL(string: origin.absoluteString + path)
    }

    private static func nonEmpty(_ value: Any?) -> String? {
        guard let text = value as? String else { return nil }
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty ? nil : trimmed
    }

    private static func intValue(_ value: Any?) -> Int? {
        if let int = value as? Int { return int }
        if let number = value as? NSNumber { return number.intValue }
        if let text = value as? String { return Int(text) }
        return nil
    }

    private static func intArray(_ value: Any?) -> [Int] {
        guard let array = value as? [Any] else { return [] }
        return array.compactMap(intValue)
    }
}
