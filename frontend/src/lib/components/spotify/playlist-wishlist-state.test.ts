import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { SpotifyApiPlaylist, WishlistSource } from '#lib/api-client.ts';

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({
  afterNavigate: vi.fn(),
  goto: vi.fn(),
  replaceState: vi.fn()
}));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/spotify?tab=playlists&playlist=pl-1'),
    data: {
      user: { id: 'u1', email: 'owner@example.com', role: 'Admin', isAdmin: true, capabilities: [] }
    }
  }
}));

import PlaylistTileCard from '#lib/components/PlaylistTileCard.svelte';
import PlaylistDetailView from './PlaylistDetailView.svelte';

const samplePlaylist: SpotifyApiPlaylist = {
  spotifyId: 'pl-1',
  name: 'Late Night Synthwave',
  description: 'Driving synth tracks and midnight instrumentals.',
  imageUrl: null,
  trackCount: 64,
  ownerName: 'Jeffrey'
};

const trackedSource: WishlistSource = {
  id: 42,
  sourceType: 'Playlist',
  spotifyPlaylistId: 'pl-1',
  provider: 'spotify',
  name: 'Late Night Synthwave',
  imageUrl: null,
  autoSync: true,
  createdAtUtc: '2026-12-01T00:00:00Z',
  itemCount: 64
};

describe('PlaylistTileCard Spotify wishlist badge', () => {
  it('renders the Add to wishlist button when not tracked', () => {
    const { body } = render(PlaylistTileCard, {
      props: {
        title: samplePlaylist.name,
        subtitle: `${samplePlaylist.trackCount} tracks · ${samplePlaylist.ownerName}`,
        coverUrl: samplePlaylist.imageUrl,
        href: '/spotify?tab=playlists&playlist=pl-1',
        completed: false,
        completedLabel: 'In wishlist',
        onAction: vi.fn(),
        actionAriaLabel: `Add “${samplePlaylist.name}” to the wishlist`,
        actionTitle: 'Add to wishlist'
      }
    });

    expect(body).toContain('aria-label="Add “Late Night Synthwave” to the wishlist"');
    expect(body).not.toContain('aria-label="In wishlist"');
  });

  it('renders a primary check badge instead of the plus button when tracked', () => {
    const { body } = render(PlaylistTileCard, {
      props: {
        title: samplePlaylist.name,
        subtitle: `${samplePlaylist.trackCount} tracks · ${samplePlaylist.ownerName}`,
        coverUrl: samplePlaylist.imageUrl,
        href: '/spotify?tab=playlists&playlist=pl-1',
        completed: true,
        completedLabel: 'In wishlist',
        onAction: vi.fn(),
        actionAriaLabel: `Add “${samplePlaylist.name}” to the wishlist`,
        actionTitle: 'Add to wishlist'
      }
    });

    expect(body).toContain('role="img"');
    expect(body).toContain('aria-label="In wishlist"');
    expect(body).not.toContain('aria-label="Add “Late Night Synthwave” to the wishlist"');
  });
});

describe('PlaylistDetailView wishlist controls', () => {
  it('shows the Add to wishlist hero button when the playlist is not tracked', () => {
    const { body } = render(PlaylistDetailView, {
      props: {
        playlist: samplePlaylist,
        backHref: '/spotify?tab=playlists',
        wishlistSource: null,
        onAddToWishlist: vi.fn()
      }
    });

    expect(body).toContain('Add to wishlist');
    expect(body).not.toContain('Playing Spotify playlists here is coming soon.');
    expect(body).not.toContain('Auto-sync new tracks');
    expect(body).not.toContain('Remove from wishlist');
  });

  it('shows the Wishlist grouped section with auto-sync switch and remove action when tracked', () => {
    const { body } = render(PlaylistDetailView, {
      props: {
        playlist: samplePlaylist,
        backHref: '/spotify?tab=playlists',
        wishlistSource: trackedSource,
        onAddToWishlist: vi.fn(),
        onToggleAutoSync: vi.fn(async () => {}),
        onRemoveFromWishlist: vi.fn(async () => {})
      }
    });

    expect(body).not.toContain('Add to wishlist');
    expect(body).toContain('Wishlist');
    expect(body).toContain('Auto-sync new tracks');
    expect(body).toContain('Remove from wishlist');
    expect(body).toContain('New tracks added to this playlist are added to your wishlist.');
    expect(body).toContain('aria-checked="true"');
  });

  it('reflects auto-sync off when the tracked source has autoSync false', () => {
    const { body } = render(PlaylistDetailView, {
      props: {
        playlist: samplePlaylist,
        backHref: '/spotify?tab=playlists',
        wishlistSource: { ...trackedSource, autoSync: false },
        onAddToWishlist: vi.fn(),
        onToggleAutoSync: vi.fn(async () => {}),
        onRemoveFromWishlist: vi.fn(async () => {})
      }
    });

    expect(body).toContain('aria-checked="false"');
  });
});

describe('Spotify playlist deep-link recovery and empty state wiring', () => {
  const srcRoot = resolve(import.meta.dirname, '..', '..', '..');
  const readSrc = (relPath: string) => readFileSync(resolve(srcRoot, relPath), 'utf8');

  it('preserves deep-linked playlist URLs on fetch error and offers LoadErrorState retry', () => {
    const spotifyPage = readSrc('routes/(app)/spotify/+page.svelte');
    expect(spotifyPage).toContain(
      'if (playlistParam && playlistsLoaded && !playlistsError && !selectedPlaylist)'
    );
    expect(spotifyPage).toContain('title="Couldn\'t load playlist"');
    expect(spotifyPage).toContain('onRetry={loadPlaylists}');
    expect(spotifyPage).toContain('fetchWishlistSources');
    expect(spotifyPage).toContain("source.sourceType === 'Playlist' && source.spotifyPlaylistId");
    expect(spotifyPage).toContain('completed={playlistSourcesBySpotifyId.has(playlist.spotifyId)}');
    expect(spotifyPage).toContain('completedLabel="In wishlist"');
  });

  it('uses EmptyState with page-scope hint and Clear search action in PlaylistDetailView', () => {
    const detailView = readSrc('lib/components/spotify/PlaylistDetailView.svelte');
    expect(detailView).toContain('<EmptyState');
    expect(detailView).toContain(
      "tracks.length < total ? 'No matches on this page' : 'No matching tracks'"
    );
    expect(detailView).toContain("label: 'Clear search'");
    expect(detailView).toContain('<AlertDialog.Root bind:open={confirmRemove}>');
  });
});
