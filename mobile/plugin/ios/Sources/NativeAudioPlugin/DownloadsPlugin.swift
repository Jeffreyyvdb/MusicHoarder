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
        CAPPluginMethod(name: "openOffline", returnType: CAPPluginReturnPromise)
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
            center.onChange = { [weak self] in self?.announceChange() }
            center.cookies = { [weak self] done in
                guard let store = self?.bridge?.webView?.configuration.websiteDataStore.httpCookieStore
                else { return done([]) }
                store.getAllCookies(done)
            }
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
              webView.backForwardList.currentItem == nil,
              let songs = DownloadCenter.shared.store?.manifest.songs.values,
              songs.contains(where: { $0.state == .ready }) else { return }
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
        DispatchQueue.main.async {
            DownloadCenter.shared.open(owner: owner)
            call.resolve(self.library())
        }
    }

    @objc func library(_ call: CAPPluginCall) {
        DispatchQueue.main.async { call.resolve(self.library()) }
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
        DispatchQueue.main.async {
            DownloadCenter.shared.keep(collection, songs: songs, appending: append)
            call.resolve(self.library())
        }
    }

    @objc func removeCollection(_ call: CAPPluginCall) {
        let id = call.getString("id") ?? ""
        DispatchQueue.main.async {
            DownloadCenter.shared.remove(collection: id)
            call.resolve(self.library())
        }
    }

    @objc func removeSong(_ call: CAPPluginCall) {
        let id = call.getInt("id") ?? -1
        DispatchQueue.main.async {
            DownloadCenter.shared.remove(song: id)
            call.resolve(self.library())
        }
    }

    @objc func removeAll(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            DownloadCenter.shared.removeAll()
            call.resolve(self.library())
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

    // MARK: - Helpers

    private func library() -> JSObject {
        let center = DownloadCenter.shared
        guard let store = center.store else {
            return ["songs": JSArray(), "collections": JSArray(), "bytes": 0, "waitsForWifi": false]
        }
        let songs = store.manifest.songs.values.map { song -> JSValue in
            var entry: JSObject = [
                "id": song.id, "url": song.url, "title": song.title, "artist": song.artist,
                "album": song.album, "state": song.state.rawValue
            ]
            if let duration = song.duration { entry["duration"] = duration }
            if let failure = song.failure { entry["failure"] = failure.rawValue }
            if let artwork = song.artwork { entry["artwork"] = artwork }
            if let cover = cover(song.artwork, in: store) { entry["cover"] = cover }
            return entry
        }
        let collections = store.manifest.collections.map { collection -> JSValue in
            var entry: JSObject = [
                "id": collection.id, "title": collection.title, "subtitle": collection.subtitle,
                "songIds": collection.songIds.map { $0 as JSValue }
            ]
            if let cover = cover(collection.artwork, in: store) { entry["cover"] = cover }
            return entry
        }
        return [
            "songs": songs, "collections": collections,
            "bytes": Double(store.manifest.readyBytes), "waitsForWifi": center.waitsForWifi
        ]
    }

    /// A stored cover as an address the bundled page can draw.
    private func cover(_ artwork: String?, in store: DownloadStore) -> String? {
        guard let file = artwork.flatMap(store.localArt(for:)) else { return nil }
        return bridge?.portablePath(fromLocalURL: file)?.absoluteString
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
