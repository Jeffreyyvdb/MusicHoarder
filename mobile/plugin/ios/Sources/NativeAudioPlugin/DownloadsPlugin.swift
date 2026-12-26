import Capacitor
import Foundation
import OfflineMusic
import WebKit

/// The pages' side of the music kept on the device. Two pages use it: the web app, which asks for
/// downloads (`frontend/src/lib/native/downloads.ts`), and the app's bundled page, which plays them
/// when the server cannot be reached (`mobile/www/offline.js`). There is no Android twin yet: that
/// shell has no `Downloads` plugin, and the web app offers no downloads there.
/// One protocol: add methods and fields, never rename or remove them.
@objc(DownloadsPlugin)
public class DownloadsPlugin: CAPPlugin, CAPBridgedPlugin {
    public let identifier = "DownloadsPlugin"
    public let jsName = "Downloads"
    public let pluginMethods: [CAPPluginMethod] = [
        CAPPluginMethod(name: "open", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "library", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "saveOfflineLibrary", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "offlineLibrary", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "clearOfflineLibrary", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "syncOfflineMedia", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "offlineMedia", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "keep", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "removeCollection", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "removeSong", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "removeAll", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "removeOwner", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "openOffline", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "retryFailed", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "storage", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "policy", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "setPolicy", returnType: CAPPluginReturnPromise)
    ]

    /// How long the first page gets to answer before the downloads are offered instead. With no
    /// network at all the web view fails at once; on a network that leads nowhere (a plane's, a
    /// hotel's) it would sit on a blank screen for a minute.
    private static let firstPageTimeout: TimeInterval = 10
    /// A long list finishes many songs a second when they are small; the page redraws once.
    private static let changeDelay: TimeInterval = 0.3

    /// Serial background queue for coalescing change notifications and building delta payloads off main.
    private let payloadQueue = DispatchQueue(label: "com.musichoarder.downloads.payload", qos: .userInitiated)
    private var changePending = false

    override public func load() {
        DispatchQueue.main.async {
            let center = DownloadCenter.shared
            center.setCallbacks(
                onChange: { [weak self] in self?.announceChange() },
                cookies: { [weak self] done in
                    DispatchQueue.main.async {
                        guard let store = self?.bridge?.webView?.configuration.websiteDataStore.httpCookieStore
                        else { return done([]) }
                        store.getAllCookies(done)
                    }
                }
            )
            center.attach(serverURL: self.bridge?.config.serverURL)
            // What finished while the app was away is handed over now.
            center.wake()
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.firstPageTimeout) { [weak self] in
            self?.giveUpOnFirstPage()
        }
    }

    /// Stopping a load that has shown nothing yet makes it fail, and a failed load is answered with
    /// the bundled page (`errorPath`).
    private func giveUpOnFirstPage() {
        guard let webView = bridge?.webView, webView.isLoading,
              webView.backForwardList.currentItem == nil else { return }
        guard DownloadCenter.shared.hasOfflineContent(forServerOrigin: bridge?.config.serverURL) else { return }
        webView.stopLoading()
    }

    private func announceChange() {
        payloadQueue.async { [weak self] in
            guard let self, !self.changePending else { return }
            self.changePending = true
            self.payloadQueue.asyncAfter(deadline: .now() + Self.changeDelay) { [weak self] in
                guard let self else { return }
                self.changePending = false
                DownloadCenter.shared.drainDelta { [weak self] delta in
                    guard let self, let delta else { return }
                    let payload = Self.deltaPayload(from: delta)
                    DispatchQueue.main.async {
                        self.notifyListeners("changed", data: payload)
                    }
                }
            }
        }
    }

    // MARK: - Methods

    /// `owner`: the server and the account signed in to it. Its downloads are the ones every other
    /// call is about, until another account is opened.
    @objc func open(_ call: CAPPluginCall) {
        guard let owner = call.getString("owner"),
              DownloadStore.owner(owner, matchesServerOrigin: bridge?.config.serverURL) else {
            call.reject("An owner on this server is needed.")
            return
        }
        let compact = call.getBool("compact") ?? false
        let portablePath = makePortablePathResolver()
        DownloadCenter.shared.open(owner: owner) { snapshot in
            let payload = Self.libraryPayload(from: snapshot, compact: compact, portablePath: portablePath)
            DispatchQueue.main.async {
                call.resolve(payload)
            }
        }
    }

    @objc func library(_ call: CAPPluginCall) {
        let compact = call.getBool("compact") ?? false
        let serverURL = bridge?.config.serverURL
        let portablePath = makePortablePathResolver()
        DownloadCenter.shared.library { snapshot in
            let effective = snapshot.belongs(toServerOrigin: serverURL)
                ? snapshot
                : .empty(version: snapshot.version)
            let payload = Self.libraryPayload(from: effective, compact: compact, portablePath: portablePath)
            DispatchQueue.main.async {
                call.resolve(payload)
            }
        }
    }

    @objc func saveOfflineLibrary(_ call: CAPPluginCall) {
        guard let json = call.getString("json"), !json.isEmpty else { return call.reject("A snapshot is needed.") }
        changeOfflineData(call, .save(json))
    }

    @objc func clearOfflineLibrary(_ call: CAPPluginCall) {
        changeOfflineData(call, .clear)
    }

    @objc func syncOfflineMedia(_ call: CAPPluginCall) {
        guard let lyrics = call.getBool("lyrics"), let videos = call.getBool("videos") else {
            return call.reject("Both media preferences are needed.")
        }
        changeOfflineData(call, .sync(lyrics: lyrics, videos: videos))
    }

    private func changeOfflineData(_ call: CAPPluginCall, _ change: DownloadCenter.OfflineChange) {
        guard let owner = call.getString("owner"), !owner.isEmpty else { return call.reject("An owner is needed.") }
        DownloadCenter.shared.changeOfflineData(change, owner: owner, serverURL: bridge?.config.serverURL) { result in
            DispatchQueue.main.async {
                switch result {
                case .success: call.resolve()
                case .failure(let error):
                    let code = DownloadStore.isOutOfSpaceError(error) ? "space" : nil
                    call.reject(error.localizedDescription, code, error)
                }
            }
        }
    }

    @objc func offlineLibrary(_ call: CAPPluginCall) {
        DownloadCenter.shared.offlineLibrary(serverURL: bridge?.config.serverURL) { snapshot in
            DispatchQueue.main.async {
                guard let snapshot else { return call.resolve([:]) }
                call.resolve(["owner": snapshot.owner, "json": snapshot.json])
            }
        }
    }

    @objc func offlineMedia(_ call: CAPPluginCall) {
        guard let owner = call.getString("owner"), let id = call.getInt("id") else {
            return call.reject("An owner and song are needed.")
        }
        let portablePath = makePortablePathResolver()
        DownloadCenter.shared.offlineMedia(owner: owner, serverURL: bridge?.config.serverURL, id: id) { media in
            DispatchQueue.main.async {
                var payload: JSObject = [:]
                if let lyrics = media?.lyrics { payload["lyrics"] = lyrics }
                if let video = media?.video, let stream = portablePath(video.file) {
                    payload["video"] = video.json
                    payload["stream"] = stream
                }
                call.resolve(payload)
            }
        }
    }

    /// Keep `collection` with these songs: exactly these, or these as well with `append`.
    @objc func keep(_ call: CAPPluginCall) {
        guard let raw = call.getObject("collection"), let id = raw["id"] as? String, !id.isEmpty else {
            call.reject("A collection is needed.")
            return
        }
        let songs = (call.getArray("songs") ?? []).compactMap { ($0 as? JSObject).flatMap(Self.song) }
        let collection = DownloadCollection(
            id: id, title: raw["title"] as? String ?? "", subtitle: raw["subtitle"] as? String ?? "",
            artwork: Self.webAddress(raw["artwork"]), songIds: songs.map(\.id))
        let append = call.getBool("append") ?? false
        let compact = call.getBool("compact") ?? false
        let portablePath = makePortablePathResolver()
        DownloadCenter.shared.keep(collection, songs: songs, appending: append) { result in
            Self.finish(call, with: result, compact: compact, portablePath: portablePath)
        }
    }

    @objc func removeCollection(_ call: CAPPluginCall) {
        let id = call.getString("id") ?? ""
        let compact = call.getBool("compact") ?? false
        let portablePath = makePortablePathResolver()
        DownloadCenter.shared.remove(collection: id) { result in
            Self.finish(call, with: result, compact: compact, portablePath: portablePath)
        }
    }

    @objc func removeSong(_ call: CAPPluginCall) {
        let id = call.getInt("id") ?? -1
        let compact = call.getBool("compact") ?? false
        let portablePath = makePortablePathResolver()
        DownloadCenter.shared.remove(song: id) { result in
            Self.finish(call, with: result, compact: compact, portablePath: portablePath)
        }
    }

    @objc func removeAll(_ call: CAPPluginCall) {
        let compact = call.getBool("compact") ?? false
        let portablePath = makePortablePathResolver()
        DownloadCenter.shared.removeAll { result in
            Self.finish(call, with: result, compact: compact, portablePath: portablePath)
        }
    }

    /// Removes what is kept for `owner`, whichever account is open, and leaves the others alone.
    @objc func removeOwner(_ call: CAPPluginCall) {
        guard let owner = call.getString("owner"),
              DownloadStore.owner(owner, matchesServerOrigin: bridge?.config.serverURL) else {
            call.reject("An owner on this server is needed.")
            return
        }
        DownloadCenter.shared.remove(owner: owner) { result in
            DispatchQueue.main.async {
                switch result {
                case .success: call.resolve()
                case .failure(let error): call.reject(error.localizedDescription, nil, error)
                }
            }
        }
    }

    /// Load the bundled offline page directly so a loaded web session can switch to downloaded
    /// collections when connectivity drops, without stopping NativeAudio or clearing the server.
    @objc func openOffline(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            guard let webView = self.bridge?.webView,
                  let url = self.bridge?.config.errorPathURL
                      ?? self.bridge?.config.localURL.appendingPathComponent("index.html")
            else {
                call.reject("Offline view is not available.")
                return
            }
            call.resolve()
            webView.load(URLRequest(url: url))
        }
    }

    /// `songs`, when given: how those are asked for now, for example in another quality.
    @objc func retryFailed(_ call: CAPPluginCall) {
        let songs = (call.getArray("songs") ?? []).compactMap { ($0 as? JSObject).flatMap(Self.song) }
        let compact = call.getBool("compact") ?? false
        let portablePath = makePortablePathResolver()
        DownloadCenter.shared.retryFailed(as: songs) { result in
            Self.finish(call, with: result, compact: compact, portablePath: portablePath)
        }
    }

    /// The room left on the phone, for the page to show before a long download. No `freeBytes`
    /// when iOS does not say. `compressed`: this build downloads a song from its `source`.
    @objc func storage(_ call: CAPPluginCall) {
        payloadQueue.async {
            let free = DownloadCenter.freeBytes()
            DispatchQueue.main.async {
                guard let free else { return call.resolve(["compressed": true]) }
                call.resolve(["compressed": true, "freeBytes": Double(free)])
            }
        }
    }

    @objc func policy(_ call: CAPPluginCall) {
        DownloadCenter.shared.policy { policy in
            let payload = Self.policyPayload(policy)
            DispatchQueue.main.async {
                call.resolve(payload)
            }
        }
    }

    @objc func setPolicy(_ call: CAPPluginCall) {
        let allowCellular = call.getBool("allowCellular")
        let storageCapBytes: Int64?
        if let rawCap = call.options["storageCapBytes"] as? NSNumber {
            storageCapBytes = max(0, rawCap.int64Value)
        } else if call.options["storageCapBytes"] is NSNull {
            storageCapBytes = 0
        } else {
            storageCapBytes = nil
        }
        DownloadCenter.shared.setPolicy(allowCellular: allowCellular, storageCapBytes: storageCapBytes) { policy in
            let payload = Self.policyPayload(policy)
            DispatchQueue.main.async {
                call.resolve(payload)
            }
        }
    }

    private static func policyPayload(_ policy: DownloadCenter.Policy) -> JSObject {
        var payload: JSObject = ["allowCellular": policy.allowCellular]
        if policy.storageCapBytes > 0 {
            payload["storageCapBytes"] = Double(policy.storageCapBytes)
        }
        return payload
    }

    // MARK: - Helpers

    private func makePortablePathResolver() -> (URL) -> String? {
        { [weak bridge = self.bridge] file in
            bridge?.portablePath(fromLocalURL: file)?.absoluteString
        }
    }

    private static func finish(
        _ call: CAPPluginCall,
        with result: Result<DownloadSnapshot, Error>,
        compact: Bool,
        portablePath: (URL) -> String?
    ) {
        switch result {
        case .success(let snapshot):
            let payload = libraryPayload(from: snapshot, compact: compact, portablePath: portablePath)
            DispatchQueue.main.async {
                call.resolve(payload)
            }
        case .failure(let error):
            let code = DownloadStore.isOutOfSpaceError(error) ? "space" : nil
            DispatchQueue.main.async {
                call.reject(error.localizedDescription, code, error)
            }
        }
    }

    /// Assembles the JS dictionary for a full library snapshot. Pure and safe to run off
    /// `DispatchQueue.main`. When `compact` is `true`, unread fields (`url`, `duration`, `artwork`,
    /// `cover`) are omitted; by default (`compact: false`) all existing fields are returned.
    static func libraryPayload(
        from snapshot: DownloadSnapshot,
        compact: Bool = false,
        portablePath: (URL) -> String? = { _ in nil }
    ) -> JSObject {
        guard let owner = snapshot.owner else {
            return [
                "songs": JSArray(),
                "collections": JSArray(),
                "bytes": 0,
                "waitsForWifi": false,
                "version": snapshot.version
            ]
        }
        var portableCoverCache: [String: String] = [:]
        func cover(_ artwork: String?) -> String? {
            guard !compact, let artwork, let file = snapshot.artByCoverURL[artwork] else { return nil }
            if let cached = portableCoverCache[artwork] { return cached }
            guard let portable = portablePath(file) else { return nil }
            portableCoverCache[artwork] = portable
            return portable
        }
        let songs = snapshot.songs.map { song -> JSValue in
            var entry = songEntry(song)
            if !compact {
                entry["url"] = song.url
                if let duration = song.duration { entry["duration"] = duration }
                if let artwork = song.artwork { entry["artwork"] = artwork }
                if let cover = cover(song.artwork) { entry["cover"] = cover }
            }
            return entry
        }
        let collections = snapshot.collections.map { collection -> JSValue in
            var entry = collectionEntry(collection)
            if let cover = cover(collection.artwork) { entry["cover"] = cover }
            return entry
        }
        var payload: JSObject = [
            "songs": songs,
            "collections": collections,
            "bytes": Double(snapshot.readyBytes),
            "waitsForWifi": snapshot.waitsForWifi,
            "metered": snapshot.metered,
            "version": snapshot.version
        ]
        if !compact { payload["owner"] = owner }
        return payload
    }

    /// Assembles the O(K) delta payload emitted on `"changed"`. Safe to run off `DispatchQueue.main`.
    static func deltaPayload(from delta: DownloadDelta) -> JSObject {
        let songs = delta.songs.map { songEntry($0) as JSValue }
        var payload: JSObject = [
            "version": delta.version,
            "baseVersion": delta.baseVersion,
            "bytes": Double(delta.bytes),
            "waitsForWifi": delta.waitsForWifi,
            "metered": delta.metered,
            "songs": songs,
            "removedSongIds": delta.removedSongIds.map { $0 as JSValue },
            "fullSync": delta.fullSync
        ]
        if let collections = delta.collections {
            payload["collections"] = collections.map { collectionEntry($0) as JSValue }
        }
        if delta.coverArrived {
            payload["coverArrived"] = true
        }
        return payload
    }

    private static func songEntry(_ song: DownloadSong) -> JSObject {
        var entry: JSObject = [
            "id": song.id,
            "title": song.title,
            "artist": song.artist,
            "album": song.album,
            "state": song.state.rawValue,
            "bytes": Double(song.bytes)
        ]
        if let failure = song.failure { entry["failure"] = failure.rawValue }
        return entry
    }

    private static func collectionEntry(_ collection: DownloadCollection) -> JSObject {
        [
            "id": collection.id,
            "title": collection.title,
            "subtitle": collection.subtitle,
            "songIds": collection.songIds.map { $0 as JSValue }
        ]
    }

    private static func webAddress(_ raw: Any?) -> String? {
        guard let text = raw as? String, let scheme = URL(string: text)?.scheme?.lowercased(),
              scheme == "https" || scheme == "http" else { return nil }
        return text
    }

    private static func song(_ raw: JSObject) -> DownloadSong? {
        guard let id = raw["id"] as? Int, let url = webAddress(raw["url"]) else { return nil }
        return DownloadSong(
            id: id, url: url, title: raw["title"] as? String ?? "",
            artist: raw["artist"] as? String ?? "", album: raw["album"] as? String ?? "",
            artwork: webAddress(raw["artwork"]), duration: (raw["duration"] as? NSNumber)?.doubleValue,
            fileExtension: raw["extension"] as? String ?? "", source: webAddress(raw["source"]))
    }
}
