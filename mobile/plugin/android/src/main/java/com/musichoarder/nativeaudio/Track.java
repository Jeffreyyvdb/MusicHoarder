package com.musichoarder.nativeaudio;

import android.net.Uri;
import androidx.annotation.Nullable;
import androidx.media3.common.MediaItem;
import androidx.media3.common.MediaMetadata;

/** One song as the web player describes it. */
final class Track {

    final String url;
    final String title;
    final String artist;
    final String album;

    @Nullable
    final String artwork;

    /** The library song, when the page wants a Next on it recorded as a skip. */
    @Nullable
    final Long songId;

    /** The account the skip belongs to, so another account signing in never sends it. */
    @Nullable
    final String accountId;

    Track(
        String url, String title, String artist, String album, @Nullable String artwork,
        @Nullable Long songId, @Nullable String accountId
    ) {
        this.url = url;
        this.title = title;
        this.artist = artist;
        this.album = album;
        this.artwork = artwork;
        this.songId = songId;
        this.accountId = accountId;
    }

    /** What a media item carries for the skip outbox: whose song it is, and which. */
    static final class SkipOwner {
        final long songId;
        final String accountId;

        SkipOwner(long songId, String accountId) {
            this.songId = songId;
            this.accountId = accountId;
        }
    }

    @Nullable
    static SkipOwner skipOwnerOf(@Nullable MediaItem item) {
        Object tag = item == null || item.localConfiguration == null ? null : item.localConfiguration.tag;
        return tag instanceof SkipOwner ? (SkipOwner) tag : null;
    }

    /** The URL doubles as the media id: it is how the page and the player name the same track. */
    MediaItem toMediaItem() {
        MediaMetadata metadata = new MediaMetadata.Builder()
            .setTitle(title)
            .setArtist(artist)
            .setAlbumTitle(album)
            .setArtworkUri(artwork == null ? null : Uri.parse(artwork))
            .build();
        return new MediaItem.Builder().setMediaId(url).setUri(url).setMediaMetadata(metadata)
            .setTag(songId == null || accountId == null ? null : new SkipOwner(songId, accountId))
            .build();
    }
}
