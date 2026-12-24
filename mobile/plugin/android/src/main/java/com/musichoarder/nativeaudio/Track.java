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

    /** Per-track ReplayGain linear amplitude multiplier (1.0 = unity / disabled). */
    final float gain;

    Track(
        String url, String title, String artist, String album, @Nullable String artwork,
        @Nullable Long songId, @Nullable String accountId
    ) {
        this(url, title, artist, album, artwork, songId, accountId, 1.0f);
    }

    Track(
        String url, String title, String artist, String album, @Nullable String artwork,
        @Nullable Long songId, @Nullable String accountId, float gain
    ) {
        this.url = url;
        this.title = title;
        this.artist = artist;
        this.album = album;
        this.artwork = artwork;
        this.songId = songId;
        this.accountId = accountId;
        this.gain = Float.isFinite(gain) && gain >= 0f ? Math.min(gain, 10.0f) : 1.0f;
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
    static Track of(@Nullable MediaItem item) {
        Object tag = item == null || item.localConfiguration == null ? null : item.localConfiguration.tag;
        return tag instanceof Track ? (Track) tag : null;
    }

    @Nullable
    static SkipOwner skipOwnerOf(@Nullable MediaItem item) {
        Object tag = item == null || item.localConfiguration == null ? null : item.localConfiguration.tag;
        if (tag instanceof SkipOwner) return (SkipOwner) tag;
        if (tag instanceof Track) {
            Track track = (Track) tag;
            return track.songId == null || track.accountId == null ? null : new SkipOwner(track.songId, track.accountId);
        }
        return null;
    }

    static float gainOf(@Nullable MediaItem item) {
        Object tag = item == null || item.localConfiguration == null ? null : item.localConfiguration.tag;
        return tag instanceof Track ? ((Track) tag).gain : 1.0f;
    }

    /** The URL doubles as the media id: it is how the page and the player name the same track. */
    MediaItem toMediaItem() {
        return toMediaItem(null, null);
    }

    /**
     * Resolves audio and artwork URIs to local {@code file://} URIs when downloaded while keeping
     * {@code mediaId} equal to the remote stream URL so the page and player share one identity.
     */
    MediaItem toMediaItem(@Nullable Uri localAudioUri, @Nullable Uri localArtUri) {
        Uri audioUri = localAudioUri != null ? localAudioUri : Uri.parse(url);
        Uri artUri = localArtUri != null ? localArtUri : (artwork == null ? null : Uri.parse(artwork));
        MediaMetadata metadata = new MediaMetadata.Builder()
            .setTitle(title)
            .setArtist(artist)
            .setAlbumTitle(album)
            .setArtworkUri(artUri)
            .build();
        return new MediaItem.Builder()
            .setMediaId(url)
            .setUri(audioUri)
            .setMediaMetadata(metadata)
            .setTag(this)
            .build();
    }
}
