package com.musichoarder.nativeaudio;

import android.os.Process;
import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.annotation.OptIn;
import androidx.media3.common.MediaItem;
import androidx.media3.common.Player;
import androidx.media3.common.util.UnstableApi;
import androidx.media3.session.LibraryResult;
import androidx.media3.session.MediaLibraryService;
import androidx.media3.session.MediaSession;
import androidx.media3.session.SessionError;
import com.google.common.collect.ImmutableList;
import com.google.common.util.concurrent.Futures;
import com.google.common.util.concurrent.ListenableFuture;
import com.google.common.util.concurrent.SettableFuture;
import java.util.List;
import java.util.concurrent.Callable;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * Media3 {@link MediaLibraryService.MediaLibrarySession.Callback} serving the Android Auto browse
 * tree, search results, and queue resolution off the main thread.
 */
@OptIn(markerClass = UnstableApi.class)
final class MediaLibraryBrowseCallback implements MediaLibraryService.MediaLibrarySession.Callback {

    interface NativeQueueListener {
        void onNativeQueuePrepared();
    }

    private final CarLibraryRepository repository;
    private final ExecutorService executor;
    private final boolean ownsExecutor;
    @Nullable
    private final NativeQueueListener queueListener;
    private final ConcurrentHashMap<String, List<MediaItem>> searchCache = new ConcurrentHashMap<>();

    MediaLibraryBrowseCallback(
        CarLibraryRepository repository,
        @Nullable NativeQueueListener queueListener
    ) {
        this(
            repository,
            Executors.newFixedThreadPool(2, r -> {
                Thread t = new Thread(r, "musichoarder-car-browse");
                t.setDaemon(true);
                return t;
            }),
            true,
            queueListener
        );
    }

    MediaLibraryBrowseCallback(
        CarLibraryRepository repository,
        ExecutorService executor,
        boolean ownsExecutor,
        @Nullable NativeQueueListener queueListener
    ) {
        this.repository = repository;
        this.executor = executor;
        this.ownsExecutor = ownsExecutor;
        this.queueListener = queueListener;
    }

    void shutdown() {
        if (ownsExecutor) {
            executor.shutdownNow();
        }
    }

    @NonNull
    @Override
    public MediaSession.ConnectionResult onConnect(
        @NonNull MediaSession session,
        @NonNull MediaSession.ControllerInfo controller
    ) {
        boolean carController = controller.isTrusted()
            && (session.isAutomotiveController(controller) || session.isAutoCompanionController(controller));
        if (controller.getUid() == Process.myUid() || carController) {
            return new MediaSession.ConnectionResult.AcceptedResultBuilder(session).build();
        }
        // Keep transport commands available without granting catalog access or queue resolution.
        return new MediaSession.ConnectionResult.AcceptedResultBuilder(session)
            .setAvailableSessionCommands(MediaSession.ConnectionResult.DEFAULT_SESSION_COMMANDS)
            .setAvailablePlayerCommands(MediaSession.ConnectionResult.DEFAULT_PLAYER_COMMANDS.buildUpon()
                .remove(Player.COMMAND_SET_MEDIA_ITEM)
                .remove(Player.COMMAND_CHANGE_MEDIA_ITEMS)
                .build())
            .build();
    }

    @NonNull
    @Override
    public ListenableFuture<LibraryResult<MediaItem>> onGetLibraryRoot(
        @NonNull MediaLibraryService.MediaLibrarySession session,
        @NonNull MediaSession.ControllerInfo browser,
        @Nullable MediaLibraryService.LibraryParams params
    ) {
        return Futures.immediateFuture(LibraryResult.ofItem(repository.rootItem(), params));
    }

    @NonNull
    @Override
    public ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> onGetChildren(
        @NonNull MediaLibraryService.MediaLibrarySession session,
        @NonNull MediaSession.ControllerInfo browser,
        @NonNull String parentId,
        int page,
        int pageSize,
        @Nullable MediaLibraryService.LibraryParams params
    ) {
        return submitAsync(() -> {
            List<MediaItem> all = repository.getChildren(parentId);
            return LibraryResult.ofItemList(paginate(all, page, pageSize), params);
        });
    }

    @NonNull
    @Override
    public ListenableFuture<LibraryResult<MediaItem>> onGetItem(
        @NonNull MediaLibraryService.MediaLibrarySession session,
        @NonNull MediaSession.ControllerInfo browser,
        @NonNull String mediaId
    ) {
        return submitAsync(() -> {
            MediaItem item = repository.getItem(mediaId);
            if (item == null) {
                return LibraryResult.ofError(SessionError.ERROR_BAD_VALUE);
            }
            return LibraryResult.ofItem(item, null);
        });
    }

    @NonNull
    @Override
    public ListenableFuture<LibraryResult<Void>> onSearch(
        @NonNull MediaLibraryService.MediaLibrarySession session,
        @NonNull MediaSession.ControllerInfo browser,
        @NonNull String query,
        @Nullable MediaLibraryService.LibraryParams params
    ) {
        return submitAsync(() -> {
            List<MediaItem> results = repository.search(query);
            searchCache.put(query, results);
            session.notifySearchResultChanged(browser, query, results.size(), params);
            return LibraryResult.ofVoid(params);
        });
    }

    @NonNull
    @Override
    public ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> onGetSearchResult(
        @NonNull MediaLibraryService.MediaLibrarySession session,
        @NonNull MediaSession.ControllerInfo browser,
        @NonNull String query,
        int page,
        int pageSize,
        @Nullable MediaLibraryService.LibraryParams params
    ) {
        return submitAsync(() -> {
            List<MediaItem> results = searchCache.get(query);
            if (results == null) {
                results = repository.search(query);
                searchCache.put(query, results);
            }
            return LibraryResult.ofItemList(paginate(results, page, pageSize), params);
        });
    }

    @NonNull
    @Override
    public ListenableFuture<List<MediaItem>> onAddMediaItems(
        @NonNull MediaSession mediaSession,
        @NonNull MediaSession.ControllerInfo controller,
        @NonNull List<MediaItem> mediaItems
    ) {
        return submitAsync(() -> {
            CarLibraryRepository.QueueResolution resolved = repository.resolveForPlayback(mediaItems, 0);
            if (!resolved.mediaItems.isEmpty() && queueListener != null) {
                queueListener.onNativeQueuePrepared();
            }
            return resolved.mediaItems;
        });
    }

    @NonNull
    @Override
    public ListenableFuture<MediaSession.MediaItemsWithStartPosition> onSetMediaItems(
        @NonNull MediaSession mediaSession,
        @NonNull MediaSession.ControllerInfo controller,
        @NonNull List<MediaItem> mediaItems,
        int startIndex,
        long startPositionMs
    ) {
        return submitAsync(() -> {
            CarLibraryRepository.QueueResolution resolved = repository.resolveForPlayback(mediaItems, startIndex);
            if (!resolved.mediaItems.isEmpty() && queueListener != null) {
                queueListener.onNativeQueuePrepared();
            }
            return new MediaSession.MediaItemsWithStartPosition(
                resolved.mediaItems,
                resolved.startIndex,
                Math.max(0L, startPositionMs)
            );
        });
    }

    private <T> ListenableFuture<T> submitAsync(Callable<T> task) {
        SettableFuture<T> future = SettableFuture.create();
        executor.execute(() -> {
            try {
                future.set(task.call());
            } catch (Throwable t) {
                future.setException(t);
            }
        });
        return future;
    }

    private static ImmutableList<MediaItem> paginate(List<MediaItem> all, int page, int pageSize) {
        if (all.isEmpty()) return ImmutableList.of();
        if (page < 0 || pageSize <= 0) return ImmutableList.copyOf(all);
        long startLong = (long) page * (long) pageSize;
        if (startLong >= all.size()) return ImmutableList.of();
        int start = (int) startLong;
        int end = (int) Math.min((long) all.size(), startLong + pageSize);
        return ImmutableList.copyOf(all.subList(start, end));
    }
}
