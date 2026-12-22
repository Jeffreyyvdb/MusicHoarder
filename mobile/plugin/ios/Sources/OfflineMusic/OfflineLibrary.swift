import Foundation

/// A video becomes playable only when both the sync information and the movie are on disk.
public struct OfflineMedia {
    public let lyrics: String?
    public let video: (json: String, file: URL)?
}

public struct OfflineMediaJob: Hashable, Sendable {
    public enum Kind: String, CaseIterable, Sendable {
        case lyrics = "lyrics.json"
        case video = "video.json"
        case stream = "mp4"
    }

    public let id: Int
    public let kind: Kind

    public init(id: Int, kind: Kind) {
        self.id = id
        self.kind = kind
    }

    public func url(for owner: String) -> URL? {
        guard let origin = DownloadStore.ownerOrigin(of: owner) else { return nil }
        switch kind {
        case .lyrics: return URL(string: "\(origin)/api/mh/api/tracks/\(id)/lyrics")
        case .video: return URL(string: "\(origin)/api/mh/songs/\(id)/video")
        case .stream: return URL(string: "\(origin)/api/mh/songs/\(id)/video/stream")
        }
    }

    var fileName: String { "\(id).\(kind.rawValue)" }
}

extension DownloadStore {
    private var libraryFile: URL { root.appendingPathComponent("library.json") }
    private var mediaDir: URL { root.appendingPathComponent("media", isDirectory: true) }

    public var hasOfflineLibrary: Bool {
        !offlineAccessRevoked && FileManager.default.fileExists(atPath: libraryFile.path)
    }

    public func allowsOfflineAccess(owner: String, serverURL: URL?) -> Bool {
        !offlineAccessRevoked && self.owner == owner && Self.owner(owner, matchesServerOrigin: serverURL)
    }

    public func saveOfflineLibrary(_ json: String) throws {
        guard !offlineAccessRevoked else { throw CocoaError(.fileWriteNoPermission) }
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try Data(json.utf8).write(to: libraryFile, options: .atomic)
    }

    public func offlineLibrary() -> String? {
        guard !offlineAccessRevoked else { return nil }
        return try? String(contentsOf: libraryFile, encoding: .utf8)
    }

    /// Sign-out closes the write window even when a delayed save arrives after the deletion.
    /// The next explicit account open creates a fresh store.
    public func clearOfflineLibrary() throws {
        offlineAccessRevoked = true
        if FileManager.default.fileExists(atPath: libraryFile.path) {
            try FileManager.default.removeItem(at: libraryFile)
        }
        try removeOfflineMedia()
    }

    func removeOfflineMedia() throws {
        presentMediaFiles = []
        if FileManager.default.fileExists(atPath: mediaDir.path) {
            try FileManager.default.removeItem(at: mediaDir)
        }
    }

    func discardMedia(song id: Int) {
        for kind in OfflineMediaJob.Kind.allCases {
            let name = OfflineMediaJob(id: id, kind: kind).fileName
            if presentMediaFiles.remove(name) != nil {
                try? FileManager.default.removeItem(at: mediaDir.appendingPathComponent(name))
            }
        }
    }

    /// Reconcile the directory index once per sync. A missing movie with existing metadata
    /// resumes at the stream request after interruption.
    public func syncOfflineMedia(lyrics: Bool, videos: Bool) throws -> [OfflineMediaJob] {
        guard !offlineAccessRevoked else { return [] }
        guard lyrics || videos else {
            try removeOfflineMedia()
            return []
        }
        var keep: Set<String> = []
        var missing: [OfflineMediaJob] = []
        for song in manifest.songs.values where song.state == .ready {
            if lyrics {
                let job = OfflineMediaJob(id: song.id, kind: .lyrics)
                keep.insert(job.fileName)
                if !presentMediaFiles.contains(job.fileName) { missing.append(job) }
            }
            if videos {
                let info = OfflineMediaJob(id: song.id, kind: .video)
                let stream = OfflineMediaJob(id: song.id, kind: .stream)
                keep.insert(info.fileName)
                if presentMediaFiles.contains(info.fileName) {
                    keep.insert(stream.fileName)
                    if !presentMediaFiles.contains(stream.fileName) { missing.append(stream) }
                } else {
                    missing.append(info)
                }
            }
        }
        for name in presentMediaFiles.subtracting(keep) {
            try FileManager.default.removeItem(at: mediaDir.appendingPathComponent(name))
            presentMediaFiles.remove(name)
        }
        return missing
    }

    /// Only a complete, playable video response can advance to an MP4 transfer.
    public func takeMedia(_ temporary: URL, job: OfflineMediaJob, mimeType: String?) throws -> Bool {
        guard !offlineAccessRevoked, manifest.songs[job.id]?.state == .ready else { return false }
        let file = mediaDir.appendingPathComponent(job.fileName)
        switch job.kind {
        case .lyrics, .video:
            guard mimeType == "application/json" else { return false }
            let data = try Data(contentsOf: temporary)
            guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any] else { return false }
            if job.kind == .video {
                guard json["status"] as? String == "Ready", json["fileMissing"] as? Bool != true else { return false }
            } else {
                guard json["id"] as? Int == job.id else { return false }
            }
            try FileManager.default.createDirectory(at: mediaDir, withIntermediateDirectories: true)
            try data.write(to: file, options: .atomic)
        case .stream:
            guard mimeType == "video/mp4",
                  presentMediaFiles.contains(OfflineMediaJob(id: job.id, kind: .video).fileName),
                  let size = try temporary.resourceValues(forKeys: [.fileSizeKey]).fileSize, size > 0 else { return false }
            try move(temporary, to: file)
        }
        presentMediaFiles.insert(job.fileName)
        return true
    }

    public func offlineMedia(song id: Int) -> OfflineMedia? {
        guard !offlineAccessRevoked, manifest.songs[id]?.state == .ready else { return nil }
        func file(_ kind: OfflineMediaJob.Kind) -> URL? {
            let name = OfflineMediaJob(id: id, kind: kind).fileName
            guard presentMediaFiles.contains(name) else { return nil }
            let url = mediaDir.appendingPathComponent(name)
            guard FileManager.default.fileExists(atPath: url.path) else {
                presentMediaFiles.remove(name)
                return nil
            }
            return url
        }
        func json(_ kind: OfflineMediaJob.Kind) -> String? {
            file(kind).flatMap { try? String(contentsOf: $0, encoding: .utf8) }
        }
        let lyrics = json(.lyrics)
        if let movie = file(.stream), let info = json(.video) {
            return OfflineMedia(lyrics: lyrics, video: (info, movie))
        }
        return OfflineMedia(lyrics: lyrics, video: nil)
    }
}
