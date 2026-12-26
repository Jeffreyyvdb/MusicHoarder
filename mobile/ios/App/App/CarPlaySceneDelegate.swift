import CarPlay
import NativeAudioPlugin
import UIKit

/// CarPlay scene delegate providing a 4-tab audio template hierarchy:
/// Recently Played, Playlists, Albums, and Downloads, capped at 3 browse levels
/// (Tab Bar -> Tab List -> Collection Tracks -> Now Playing).
final class CarPlaySceneDelegate: UIResponder, CPTemplateApplicationSceneDelegate {
    private var interfaceController: CPInterfaceController?
    private var downloadsObserver: NSObjectProtocol?

    private lazy var recentTab: CPListTemplate = {
        let template = CPListTemplate(title: "Recent", sections: [])
        template.tabTitle = "Recent"
        template.tabImage = UIImage(systemName: "clock.arrow.circlepath")
        template.emptyViewTitleVariants = ["Loading Recent…"]
        return template
    }()

    private lazy var playlistsTab: CPListTemplate = {
        let template = CPListTemplate(title: "Playlists", sections: [])
        template.tabTitle = "Playlists"
        template.tabImage = UIImage(systemName: "music.note.list")
        template.emptyViewTitleVariants = ["Loading Playlists…"]
        return template
    }()

    private lazy var albumsTab: CPListTemplate = {
        let template = CPListTemplate(title: "Albums", sections: [])
        template.tabTitle = "Albums"
        template.tabImage = UIImage(systemName: "square.stack")
        template.emptyViewTitleVariants = ["Loading Albums…"]
        return template
    }()

    private lazy var downloadsTab: CPListTemplate = {
        let template = CPListTemplate(title: "Downloads", sections: [])
        template.tabTitle = "Downloads"
        template.tabImage = UIImage(systemName: "arrow.down.circle")
        template.emptyViewTitleVariants = ["Loading Downloads…"]
        return template
    }()

    func templateApplicationScene(
        _ templateApplicationScene: CPTemplateApplicationScene,
        didConnect interfaceController: CPInterfaceController
    ) {
        self.interfaceController = interfaceController

        let tabBar = CPTabBarTemplate(templates: [
            recentTab,
            playlistsTab,
            albumsTab,
            downloadsTab
        ])
        interfaceController.setRootTemplate(tabBar, animated: false, completion: nil)

        downloadsObserver = NotificationCenter.default.addObserver(
            forName: CarLibraryClient.downloadsChangedNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            self?.loadDownloadsTab()
        }

        refreshAllTabs()
    }

    func templateApplicationScene(
        _ templateApplicationScene: CPTemplateApplicationScene,
        didDisconnectInterfaceController interfaceController: CPInterfaceController
    ) {
        if let downloadsObserver {
            NotificationCenter.default.removeObserver(downloadsObserver)
            self.downloadsObserver = nil
        }
        self.interfaceController = nil
    }

    // MARK: - Tab loading

    private func refreshAllTabs() {
        loadRecentTab()
        loadPlaylistsTab()
        loadAlbumsTab()
        loadDownloadsTab()
    }

    private func loadRecentTab() {
        CarLibraryClient.shared.fetchRecentlyPlayed { [weak self] result in
            guard let self else { return }
            self.applyTracksResult(result, to: self.recentTab, sectionHeader: result.status == .offlineFallback ? "Offline Downloads" : nil)
        }
    }

    private func loadPlaylistsTab() {
        CarLibraryClient.shared.fetchPlaylists { [weak self] result in
            guard let self else { return }
            self.applyCollectionsResult(result, to: self.playlistsTab, sectionHeader: result.status == .offlineFallback ? "Offline Downloads" : nil)
        }
    }

    private func loadAlbumsTab() {
        CarLibraryClient.shared.fetchAlbums { [weak self] result in
            guard let self else { return }
            self.applyCollectionsResult(result, to: self.albumsTab, sectionHeader: result.status == .offlineFallback ? "Offline Downloads" : nil)
        }
    }

    private func loadDownloadsTab() {
        CarLibraryClient.shared.fetchDownloads { [weak self] result in
            guard let self else { return }
            self.applyCollectionsResult(result, to: self.downloadsTab, sectionHeader: nil)
        }
    }

    // MARK: - List rendering

    private func applyTracksResult(
        _ result: CarTrackListResult,
        to template: CPListTemplate,
        sectionHeader: String?
    ) {
        if result.tracks.isEmpty {
            template.emptyViewTitleVariants = [result.emptyTitle ?? "No Tracks"]
            template.emptyViewSubtitleVariants = result.emptySubtitle.map { [$0] } ?? []
            template.updateSections([])
            return
        }

        let tracks = result.tracks
        let items: [CPListItem] = tracks.enumerated().map { index, track in
            let subtitle = track.album.isEmpty ? track.artist : "\(track.artist) — \(track.album)"
            let item = CPListItem(text: track.title, detailText: subtitle)
            item.handler = { [weak self] _, completion in
                CarLibraryClient.shared.play(tracks: tracks, startIndex: index)
                self?.presentNowPlaying()
                completion()
            }
            loadArtwork(for: item, url: track.artworkURL)
            return item
        }

        let section = CPListSection(items: items, header: sectionHeader, sectionIndexTitle: nil)
        template.updateSections([section])
    }

    private func applyCollectionsResult(
        _ result: CarCollectionListResult,
        to template: CPListTemplate,
        sectionHeader: String?
    ) {
        if result.collections.isEmpty {
            template.emptyViewTitleVariants = [result.emptyTitle ?? "Nothing Here"]
            template.emptyViewSubtitleVariants = result.emptySubtitle.map { [$0] } ?? []
            template.updateSections([])
            return
        }

        let items: [CPListItem] = result.collections.map { collection in
            let item = CPListItem(text: collection.title, detailText: collection.subtitle)
            item.accessoryType = .disclosureIndicator
            item.handler = { [weak self] _, completion in
                self?.pushCollectionTemplate(collection)
                completion()
            }
            loadArtwork(for: item, url: collection.artworkURL)
            return item
        }

        let section = CPListSection(items: items, header: sectionHeader, sectionIndexTitle: nil)
        template.updateSections([section])
    }

    /// Pushes the Level-3 track list for a playlist, album, or downloaded collection.
    private func pushCollectionTemplate(_ collection: CarCollection) {
        guard let interfaceController else { return }
        let detailTemplate = CPListTemplate(title: collection.title, sections: [])
        detailTemplate.emptyViewTitleVariants = ["Loading Tracks…"]
        interfaceController.pushTemplate(detailTemplate, animated: true, completion: nil)

        CarLibraryClient.shared.fetchTracks(for: collection) { [weak self] result in
            guard let self else { return }
            self.applyTracksResult(result, to: detailTemplate, sectionHeader: nil)
        }
    }

    private func presentNowPlaying() {
        guard let interfaceController else { return }
        let nowPlaying = CPNowPlayingTemplate.shared
        if interfaceController.topTemplate === nowPlaying { return }
        interfaceController.pushTemplate(nowPlaying, animated: true, completion: nil)
    }

    private func loadArtwork(for item: CPListItem, url: URL?) {
        guard let url else { return }
        CarLibraryClient.shared.loadArtwork(url: url) { image in
            guard let image else { return }
            item.setImage(image)
        }
    }
}
