package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;

import android.net.Uri;
import android.os.Bundle;
import android.os.Process;
import androidx.annotation.OptIn;
import androidx.media3.common.MediaItem;
import androidx.media3.common.Player;
import androidx.media3.common.util.UnstableApi;
import androidx.media3.session.LibraryResult;
import androidx.media3.session.MediaSession;
import androidx.media3.session.SessionCommand;
import com.google.common.collect.ImmutableList;
import java.io.File;
import java.io.FileOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import okhttp3.OkHttpClient;
import okhttp3.mockwebserver.Dispatcher;
import okhttp3.mockwebserver.MockResponse;
import okhttp3.mockwebserver.MockWebServer;
import okhttp3.mockwebserver.RecordedRequest;
import org.junit.After;
import org.junit.Before;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;
import org.junit.runner.RunWith;
import org.robolectric.Robolectric;
import org.robolectric.RobolectricTestRunner;
import org.robolectric.Shadows;
import org.robolectric.android.controller.ServiceController;
import org.robolectric.annotation.Config;

@RunWith(RobolectricTestRunner.class)
@Config(sdk = 34)
@OptIn(markerClass = UnstableApi.class)
public class MediaLibraryBrowseCallbackTest {

    @Rule
    public TemporaryFolder tmp = new TemporaryFolder();

    private ExecutorService executor;
    private MockWebServer server;

    @Before
    public void setUp() throws Exception {
        executor = Executors.newSingleThreadExecutor();
        server = new MockWebServer();
        server.start();
    }

    @After
    public void tearDown() throws Exception {
        executor.shutdownNow();
        server.shutdown();
    }

    @Test
    public void browsingAndQueueResolutionAreLimitedToTheAppAndTrustedCarControllers() {
        CarLibraryRepository repo = new CarLibraryRepository(
            new OkHttpClient(), () -> null, () -> DownloadStore.Snapshot.empty(0), emptyFileResolver()
        );
        MediaLibraryBrowseCallback callback = new MediaLibraryBrowseCallback(repo, executor, false, null);
        ServiceController<PlaybackService> service = Robolectric.buildService(PlaybackService.class).create();
        try {
            int appUid = Process.myUid();
            MediaSession.ControllerInfo ownApp = MediaSession.ControllerInfo.createTestOnlyControllerInfo(
                service.get().getPackageName(), 1, appUid, 1, 0, false, Bundle.EMPTY
            );
            MediaSession session = service.get().onGetSession(ownApp);
            assertNotNull(session);
            MediaSession.ControllerInfo trustedCar = MediaSession.ControllerInfo.createTestOnlyControllerInfo(
                "com.google.android.projection.gearhead", 1, appUid + 1, 1, 0, true, Bundle.EMPTY
            );
            MediaSession.ControllerInfo otherApp = MediaSession.ControllerInfo.createTestOnlyControllerInfo(
                "com.example.controller", 1, appUid + 2, 1, 0, true, Bundle.EMPTY
            );

            for (MediaSession.ControllerInfo allowed : List.of(ownApp, trustedCar)) {
                MediaSession.ConnectionResult result = callback.onConnect(session, allowed);
                assertTrue(result.availableSessionCommands.contains(SessionCommand.COMMAND_CODE_LIBRARY_SEARCH));
                assertTrue(result.availablePlayerCommands.contains(Player.COMMAND_SET_MEDIA_ITEM));
            }
            MediaSession.ControllerInfo untrustedCar = MediaSession.ControllerInfo.createTestOnlyControllerInfo(
                "com.google.android.projection.gearhead", 1, appUid + 3, 1, 0, false, Bundle.EMPTY
            );
            for (MediaSession.ControllerInfo restricted : List.of(otherApp, untrustedCar)) {
                MediaSession.ConnectionResult result = callback.onConnect(session, restricted);
                assertTrue(result.isAccepted);
                assertTrue(result.availablePlayerCommands.contains(Player.COMMAND_PLAY_PAUSE));
                assertFalse(result.availableSessionCommands.contains(SessionCommand.COMMAND_CODE_LIBRARY_SEARCH));
                assertFalse(result.availableSessionCommands.contains(SessionCommand.COMMAND_CODE_LIBRARY_GET_CHILDREN));
                assertFalse(result.availablePlayerCommands.contains(Player.COMMAND_SET_MEDIA_ITEM));
                assertFalse(result.availablePlayerCommands.contains(Player.COMMAND_CHANGE_MEDIA_ITEMS));
            }
        } finally {
            service.destroy();
        }
    }

    @Test
    public void aCarItemIsProtectedFromEvictionByItsStreamUrlNotItsBrowseId() {
        String url = "https://music.example/songs/7/stream";
        Track track = new Track(url, "Title", "Artist", "Album", null, 7L, null, 1.0f);
        MediaItem car = new MediaItem.Builder().setMediaId("track:download:x:7").setUri("file:///song").setTag(track).build();
        MediaItem page = new MediaItem.Builder().setMediaId(url).setUri(url).build();

        assertEquals(url, AudioEngine.downloadUrl(car));
        assertEquals(url, AudioEngine.downloadUrl(page));
    }

    @Test
    public void rootAndFourBrowseTabs() throws Exception {
        CarLibraryRepository repo = new CarLibraryRepository(
            new OkHttpClient(),
            () -> null,
            () -> DownloadStore.Snapshot.empty(0),
            emptyFileResolver()
        );
        MediaLibraryBrowseCallback callback = new MediaLibraryBrowseCallback(repo, executor, false, null);

        LibraryResult<MediaItem> rootResult = callback.onGetLibraryRoot(null, null, null).get(5, TimeUnit.SECONDS);
        assertEquals(LibraryResult.RESULT_SUCCESS, rootResult.resultCode);
        assertNotNull(rootResult.value);
        assertEquals(CarLibraryRepository.ROOT_ID, rootResult.value.mediaId);

        LibraryResult<ImmutableList<MediaItem>> tabsResult = callback
            .onGetChildren(null, null, CarLibraryRepository.ROOT_ID, 0, 20, null)
            .get(5, TimeUnit.SECONDS);
        assertEquals(LibraryResult.RESULT_SUCCESS, tabsResult.resultCode);
        assertNotNull(tabsResult.value);
        assertEquals(4, tabsResult.value.size());

        assertEquals(CarLibraryRepository.TAB_RECENT, tabsResult.value.get(0).mediaId);
        assertEquals("Recently Played", tabsResult.value.get(0).mediaMetadata.title.toString());
        assertEquals(CarLibraryRepository.TAB_PLAYLISTS, tabsResult.value.get(1).mediaId);
        assertEquals("Playlists", tabsResult.value.get(1).mediaMetadata.title.toString());
        assertEquals(CarLibraryRepository.TAB_ALBUMS, tabsResult.value.get(2).mediaId);
        assertEquals("Albums", tabsResult.value.get(2).mediaMetadata.title.toString());
        assertEquals(CarLibraryRepository.TAB_DOWNLOADS, tabsResult.value.get(3).mediaId);
        assertEquals("Downloads", tabsResult.value.get(3).mediaMetadata.title.toString());

        for (MediaItem tab : tabsResult.value) {
            assertTrue(Boolean.TRUE.equals(tab.mediaMetadata.isBrowsable));
            assertFalse(Boolean.TRUE.equals(tab.mediaMetadata.isPlayable));
        }
    }

    @Test
    public void onlineBrowseTreeFetchesRecentPlaylistsAlbumsAndTracksWithSessionCookie() throws Exception {
        final AtomicBoolean sawCookie = new AtomicBoolean(false);
        server.setDispatcher(new Dispatcher() {
            @Override
            public MockResponse dispatch(RecordedRequest request) {
                if ("session=abc123".equals(request.getHeader("Cookie"))) {
                    sawCookie.set(true);
                }
                String path = request.getPath();
                if (path != null && path.startsWith("/api/listening/stats")) {
                    return new MockResponse()
                        .setResponseCode(200)
                        .setBody(
                            "{\"recent\":[{\"songId\":10,\"title\":\"Three Little Birds\",\"artist\":\"Bob Marley\",\"album\":\"Exodus\"}]}"
                        );
                }
                if ("/api/playlists".equals(path)) {
                    return new MockResponse()
                        .setResponseCode(200)
                        .setBody(
                            "{\"playlists\":[{\"id\":7,\"name\":\"Road Trip\",\"coverUrl\":\"/api/playlists/7/cover\",\"songIds\":[10,11]}]}"
                        );
                }
                if (path != null && path.startsWith("/api/albums")) {
                    return new MockResponse()
                        .setResponseCode(200)
                        .setBody(
                            "{\"albums\":[{\"key\":\"bob/exodus\",\"title\":\"Exodus\",\"artist\":\"Bob Marley\",\"coverSongId\":10,\"trackIds\":[10,11]}]}"
                        );
                }
                if ("/songs".equals(path)) {
                    return new MockResponse()
                        .setResponseCode(200)
                        .setBody(
                            "{\"songs\":["
                                + "{\"id\":10,\"title\":\"Three Little Birds\",\"artist\":\"Bob Marley\",\"album\":\"Exodus\",\"hasCoverArt\":true,\"coverVersion\":\"v1\"},"
                                + "{\"id\":11,\"title\":\"Jamming\",\"artist\":\"Bob Marley\",\"album\":\"Exodus\",\"hasCoverArt\":true}"
                                + "]}"
                        );
                }
                return new MockResponse().setResponseCode(404);
            }
        });

        String origin = server.url("").toString().replaceAll("/$", "");
        OkHttpClient authedClient = new OkHttpClient.Builder()
            .addInterceptor(chain -> chain.proceed(chain.request().newBuilder().header("Cookie", "session=abc123").build()))
            .build();

        CarLibraryRepository repo = new CarLibraryRepository(
            authedClient,
            () -> origin,
            () -> DownloadStore.Snapshot.empty(0),
            emptyFileResolver()
        );
        MediaLibraryBrowseCallback callback = new MediaLibraryBrowseCallback(repo, executor, false, null);

        // Recent tab
        ImmutableList<MediaItem> recent = callback
            .onGetChildren(null, null, CarLibraryRepository.TAB_RECENT, 0, 20, null)
            .get(5, TimeUnit.SECONDS)
            .value;
        assertNotNull(recent);
        assertEquals(1, recent.size());
        assertEquals("Three Little Birds", recent.get(0).mediaMetadata.title.toString());
        assertTrue(Boolean.TRUE.equals(recent.get(0).mediaMetadata.isPlayable));
        assertEquals(origin + "/songs/10/stream", recent.get(0).localConfiguration.uri.toString());
        assertTrue(sawCookie.get());

        // Playlists tab -> Playlist tracks
        ImmutableList<MediaItem> playlists = callback
            .onGetChildren(null, null, CarLibraryRepository.TAB_PLAYLISTS, 0, 20, null)
            .get(5, TimeUnit.SECONDS)
            .value;
        assertNotNull(playlists);
        assertEquals(1, playlists.size());
        assertEquals("playlist:7", playlists.get(0).mediaId);
        assertEquals("Road Trip", playlists.get(0).mediaMetadata.title.toString());

        ImmutableList<MediaItem> playlistTracks = callback
            .onGetChildren(null, null, "playlist:7", 0, 20, null)
            .get(5, TimeUnit.SECONDS)
            .value;
        assertNotNull(playlistTracks);
        assertEquals(2, playlistTracks.size());
        assertEquals("Three Little Birds", playlistTracks.get(0).mediaMetadata.title.toString());
        assertEquals("Jamming", playlistTracks.get(1).mediaMetadata.title.toString());

        // Albums tab -> Album tracks
        ImmutableList<MediaItem> albums = callback
            .onGetChildren(null, null, CarLibraryRepository.TAB_ALBUMS, 0, 20, null)
            .get(5, TimeUnit.SECONDS)
            .value;
        assertNotNull(albums);
        assertEquals(1, albums.size());
        String albumMediaId = albums.get(0).mediaId;
        assertTrue(albumMediaId.startsWith(CarLibraryRepository.PREFIX_ALBUM));
        assertEquals("Exodus", albums.get(0).mediaMetadata.title.toString());

        ImmutableList<MediaItem> albumTracks = callback
            .onGetChildren(null, null, albumMediaId, 0, 20, null)
            .get(5, TimeUnit.SECONDS)
            .value;
        assertNotNull(albumTracks);
        assertEquals(2, albumTracks.size());
        assertEquals(origin + "/songs/10/cover?v=v1", albumTracks.get(0).mediaMetadata.artworkUri.toString());
    }

    @Test
    public void offlineFallbackServesDownloadStoreCollectionsTracksAndCachedArt() throws Exception {
        DownloadStore store = new DownloadStore(tmp.newFolder("downloads"), "https://music.example|user1", 1);
        String stream1 = "https://music.example/songs/1/stream";
        String stream2 = "https://music.example/songs/2/stream";
        String cover = "https://music.example/songs/1/cover";

        DownloadManifest.Song song1 = new DownloadManifest.Song(1, stream1, "Track One", "Artist A", "Offline Album", cover, 180.0, "mp3");
        DownloadManifest.Song song2 = new DownloadManifest.Song(2, stream2, "Track Two", "Artist A", "Offline Album", cover, 200.0, "mp3");
        DownloadManifest.Collection albumCol = new DownloadManifest.Collection(
            "album:offline-1",
            "Offline Album",
            "Artist A",
            cover,
            Arrays.asList(1, 2)
        );
        store.keep(albumCol, Arrays.asList(song1, song2), false);

        File tmp1 = writeTempFile("a1.mp3", "audio-1");
        File tmp2 = writeTempFile("a2.mp3", "audio-2");
        File tmpArt = writeTempFile("cover.jpg", "jpeg-bytes");
        store.take(tmp1, 1, stream1);
        store.take(tmp2, 2, stream2);
        store.takeArt(tmpArt, cover);
        store.flushIfNeeded();

        DownloadStore.Snapshot snapshot = store.snapshot(false, 1);

        // Shut down server so every network call fails immediately (simulating airplane mode).
        server.shutdown();
        String unreachableOrigin = "http://127.0.0.1:1";

        CarLibraryRepository repo = new CarLibraryRepository(
            new OkHttpClient.Builder().connectTimeout(200, TimeUnit.MILLISECONDS).build(),
            () -> unreachableOrigin,
            () -> snapshot,
            new CarLibraryRepository.LocalFileResolver() {
                @Override
                public File localAudio(String url) {
                    return url == null ? null : store.localAudio(url);
                }

                @Override
                public File localArt(String coverUrl) {
                    return coverUrl == null ? null : store.localArt(coverUrl);
                }
            }
        );

        AtomicBoolean nativeQueueMarked = new AtomicBoolean(false);
        MediaLibraryBrowseCallback callback = new MediaLibraryBrowseCallback(
            repo,
            executor,
            false,
            () -> nativeQueueMarked.set(true)
        );

        // Albums tab falls back to downloaded collections when offline.
        ImmutableList<MediaItem> offlineAlbums = callback
            .onGetChildren(null, null, CarLibraryRepository.TAB_ALBUMS, 0, 20, null)
            .get(5, TimeUnit.SECONDS)
            .value;
        assertNotNull(offlineAlbums);
        assertEquals(1, offlineAlbums.size());
        MediaItem colItem = offlineAlbums.get(0);
        assertTrue(colItem.mediaId.startsWith(CarLibraryRepository.PREFIX_DOWNLOAD));
        assertEquals("Offline Album", colItem.mediaMetadata.title.toString());
        assertNotNull(colItem.mediaMetadata.artworkUri);
        assertEquals("file", colItem.mediaMetadata.artworkUri.getScheme());

        // Drilling into the downloaded collection returns local file:// audio & art URIs.
        ImmutableList<MediaItem> tracks = callback
            .onGetChildren(null, null, colItem.mediaId, 0, 20, null)
            .get(5, TimeUnit.SECONDS)
            .value;
        assertNotNull(tracks);
        assertEquals(2, tracks.size());
        assertEquals("file", tracks.get(0).localConfiguration.uri.getScheme());
        assertEquals("file", tracks.get(0).mediaMetadata.artworkUri.getScheme());

        // Selecting track #2 resolves the full collection queue starting at index 1.
        MediaSession.MediaItemsWithStartPosition resolved = callback
            .onSetMediaItems(null, null, Collections.singletonList(tracks.get(1)), 0, 0L)
            .get(5, TimeUnit.SECONDS);
        assertEquals(2, resolved.mediaItems.size());
        assertEquals(1, resolved.startIndex);
        assertTrue(nativeQueueMarked.get());
    }

    @Test
    public void signedOutReturnsClearEmptyStateWithoutCrashing() throws Exception {
        server.setDispatcher(new Dispatcher() {
            @Override
            public MockResponse dispatch(RecordedRequest request) {
                return new MockResponse().setResponseCode(401);
            }
        });
        String origin = server.url("").toString().replaceAll("/$", "");
        CarLibraryRepository repo = new CarLibraryRepository(
            new OkHttpClient(),
            () -> origin,
            () -> DownloadStore.Snapshot.empty(0),
            emptyFileResolver()
        );
        MediaLibraryBrowseCallback callback = new MediaLibraryBrowseCallback(repo, executor, false, null);

        for (String tab : Arrays.asList(
            CarLibraryRepository.TAB_RECENT,
            CarLibraryRepository.TAB_PLAYLISTS,
            CarLibraryRepository.TAB_ALBUMS
        )) {
            ImmutableList<MediaItem> items = callback
                .onGetChildren(null, null, tab, 0, 20, null)
                .get(5, TimeUnit.SECONDS)
                .value;
            assertNotNull(items);
            assertEquals(1, items.size());
            assertTrue(items.get(0).mediaId.startsWith(CarLibraryRepository.INFO_PREFIX));
            assertFalse(Boolean.TRUE.equals(items.get(0).mediaMetadata.isBrowsable));
            assertFalse(Boolean.TRUE.equals(items.get(0).mediaMetadata.isPlayable));
            assertTrue(items.get(0).mediaMetadata.title.toString().contains("Sign in"));
        }
    }

    @Test
    public void searchMatchesOfflineDownloadedSongs() throws Exception {
        DownloadStore store = new DownloadStore(tmp.newFolder("downloads-search"), "https://music.example|user1", 1);
        String stream = "https://music.example/songs/42/stream";
        DownloadManifest.Song song = new DownloadManifest.Song(42, stream, "Midnight Drive", "Kavinsky", "OutRun", null, 240.0, "mp3");
        DownloadManifest.Collection col = new DownloadManifest.Collection("album:outrun", "OutRun", "Kavinsky", null, Collections.singletonList(42));
        store.keep(col, Collections.singletonList(song), false);
        store.take(writeTempFile("42.mp3", "audio"), 42, stream);
        store.flushIfNeeded();

        CarLibraryRepository repo = new CarLibraryRepository(
            new OkHttpClient(),
            () -> null,
            () -> store.snapshot(false, 1),
            new CarLibraryRepository.LocalFileResolver() {
                @Override
                public File localAudio(String url) {
                    return url == null ? null : store.localAudio(url);
                }

                @Override
                public File localArt(String coverUrl) {
                    return null;
                }
            }
        );
        MediaLibraryBrowseCallback callback = new MediaLibraryBrowseCallback(repo, executor, false, null);

        ImmutableList<MediaItem> results = callback
            .onGetSearchResult(null, null, "kavinsky", 0, 20, null)
            .get(5, TimeUnit.SECONDS)
            .value;
        assertNotNull(results);
        assertEquals(1, results.size());
        assertEquals("Midnight Drive", results.get(0).mediaMetadata.title.toString());
    }

    @Test
    public void playbackServiceSurvivesTaskRemovalWhenNativelyOwned() {
        ServiceController<PlaybackService> controller = Robolectric.buildService(PlaybackService.class).create();
        PlaybackService service = controller.get();
        AudioEngine engine = PlaybackService.engine();
        assertNotNull(engine);

        MediaItem item = new MediaItem.Builder()
            .setMediaId("track:download:abc:1")
            .setUri(Uri.parse("file:///tmp/song.mp3"))
            .build();
        engine.sessionPlayer().setMediaItems(Collections.singletonList(item), 0, 0L);

        assertTrue(engine.isNativeQueueOwned());
        assertTrue(engine.shouldSurviveTaskRemoval());

        service.onTaskRemoved(null);
        assertFalse(Shadows.shadowOf(service).isStoppedBySelf());
        assertTrue(engine.shouldSurviveTaskRemoval());

        // Switching to a web-owned load stops on task removal as before.
        engine.load(new Track("https://music.example/songs/1/stream", "Song", "Artist", "Album", null, 1L, "u1", 1.0f), 0, false, 1, 1);
        assertFalse(engine.isNativeQueueOwned());
        service.onTaskRemoved(null);
        assertTrue(Shadows.shadowOf(service).isStoppedBySelf());

        controller.destroy();
    }

    private File writeTempFile(String name, String contents) throws Exception {
        File f = tmp.newFile(name);
        try (FileOutputStream out = new FileOutputStream(f)) {
            out.write(contents.getBytes(StandardCharsets.UTF_8));
        }
        return f;
    }

    private static CarLibraryRepository.LocalFileResolver emptyFileResolver() {
        return new CarLibraryRepository.LocalFileResolver() {
            @Override
            public File localAudio(String url) {
                return null;
            }

            @Override
            public File localArt(String coverUrl) {
                return null;
            }
        };
    }
}
