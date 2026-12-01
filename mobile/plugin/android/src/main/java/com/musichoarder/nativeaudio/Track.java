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

    Track(String url, String title, String artist, String album, @Nullable String artwork, @Nullable Long songId) {
        this.url = url;
        this.title = title;
        this.artist = artist;
        this.album = album;
        this.artwork = artwork;
        this.songId = songId;
    }

    /** The song id a media item was built with, or null. */
    @Nullable
    static Long songIdOf(@Nullable MediaItem item) {
        Object tag = item == null || item.localConfiguration == null ? null : item.localConfiguration.tag;
        return tag instanceof Long ? (Long) tag : null;
    }

    /** The URL doubles as the media id: it is how the page and the player name the same track. */
    MediaItem toMediaItem() {
        MediaMetadata metadata = new MediaMetadata.Builder()
            .setTitle(title)
            .setArtist(artist)
            .setAlbumTitle(album)
            .setArtworkUri(artwork == null ? null : Uri.parse(artwork))
            .build();
        return new MediaItem.Builder().setMediaId(url).setUri(url).setMediaMetadata(metadata).setTag(songId).build();
    }
}
