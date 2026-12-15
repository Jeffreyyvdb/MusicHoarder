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
        CAPPluginMethod(name: "keep", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "removeCollection", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "removeSong", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "removeAll", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "openOffline", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "retryFailed", returnType: CAPPluginReturnPromise)
    ]

    /// How long the first page gets to answer before the downloads are offered instead. With no
    /// network at all the web view fails at once; on a network that leads nowhere (a plane's, a
    /// hotel's) it would sit on a blank screen for a minute.
    private static let firstPageTimeout: TimeInterval = 10
    /// A long list finishes many songs a second when they are small; the page redraws once.
    private static let changeDelay: TimeInterval = 0.3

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
        let snapshot = DownloadCenter.shared.snapshot
        guard snapshot.hasReadySongs,
              snapshot.belongs(toServerOrigin: bridge?.config.serverURL) else { return }
        webView.stopLoading()
    }

    private func announceChange() {
        guard !changePending else { return }
        changePending = true
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.changeDelay) { [weak self] in
            guard let self else { return }
            self.changePending = false
            self.notifyListeners("changed", data: [:])
        }
    }

    // MARK: - Methods

    /// `owner`: the server and the account signed in to it. Its downloads are the ones every other
    /// call is about, until another account is opened.
    @objc func open(_ call: CAPPluginCall) {
        guard let owner = call.getString("owner"), !owner.isEmpty else {
            call.reject("An owner is needed.")
            return
        }
        DownloadCenter.shared.open(owner: owner) { [weak self] snapshot in
            guard let self else { return }
            call.resolve(self.library(from: snapshot))
        }
    }

    @objc func library(_ call: CAPPluginCall) {
        DownloadCenter.shared.library { [weak self] snapshot in
            guard let self else { return }
            let effective = snapshot.belongs(toServerOrigin: self.bridge?.config.serverURL) ? snapshot : .empty
            call.resolve(self.library(from: effective))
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
        DownloadCenter.shared.keep(collection, songs: songs, appending: append) { [weak self] result in
            self?.finish(call, with: result)
        }
    }

    @objc func removeCollection(_ call: CAPPluginCall) {
        let id = call.getString("id") ?? ""
        DownloadCenter.shared.remove(collection: id) { [weak self] result in
            self?.finish(call, with: result)
        }
    }

    @objc func removeSong(_ call: CAPPluginCall) {
        let id = call.getInt("id") ?? -1
        DownloadCenter.shared.remove(song: id) { [weak self] result in
            self?.finish(call, with: result)
        }
    }

    @objc func removeAll(_ call: CAPPluginCall) {
        DownloadCenter.shared.removeAll { [weak self] result in
            self?.finish(call, with: result)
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

    @objc func retryFailed(_ call: CAPPluginCall) {
        DownloadCenter.shared.retryFailed { [weak self] result in
            self?.finish(call, with: result)
        }
    }

    // MARK: - Helpers

    private func finish(_ call: CAPPluginCall, with result: Result<DownloadSnapshot, Error>) {
        switch result {
        case .success(let snapshot):
            call.resolve(library(from: snapshot))
        case .failure(let error):
            let code = DownloadStore.isOutOfSpaceError(error) ? "space" : nil
            call.reject(error.localizedDescription, code, error)
        }
    }

    private func library(from snapshot: DownloadSnapshot) -> JSObject {
        guard snapshot.owner != nil else {
            return ["songs": JSArray(), "collections": JSArray(), "bytes": 0, "waitsForWifi": false]
        }
        var portableCoverCache: [String: String] = [:]
        func cover(_ artwork: String?) -> String? {
            guard let artwork, let file = snapshot.artByCoverURL[artwork] else { return nil }
            if let cached = portableCoverCache[artwork] { return cached }
            guard let portable = bridge?.portablePath(fromLocalURL: file)?.absoluteString else { return nil }
            portableCoverCache[artwork] = portable
            return portable
        }
        let songs = snapshot.songs.map { song -> JSValue in
            var entry: JSObject = [
                "id": song.id, "url": song.url, "title": song.title, "artist": song.artist,
                "album": song.album, "state": song.state.rawValue, "bytes": Double(song.bytes)
            ]
            if let duration = song.duration { entry["duration"] = duration }
            if let failure = song.failure { entry["failure"] = failure.rawValue }
            if let artwork = song.artwork { entry["artwork"] = artwork }
            if let cover = cover(song.artwork) { entry["cover"] = cover }
            return entry
        }
        let collections = snapshot.collections.map { collection -> JSValue in
            var entry: JSObject = [
                "id": collection.id, "title": collection.title, "subtitle": collection.subtitle,
                "songIds": collection.songIds.map { $0 as JSValue }
            ]
            if let cover = cover(collection.artwork) { entry["cover"] = cover }
            return entry
        }
        return [
            "songs": songs, "collections": collections,
            "bytes": Double(snapshot.readyBytes), "waitsForWifi": snapshot.waitsForWifi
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
            fileExtension: raw["extension"] as? String ?? "")
    }
}
