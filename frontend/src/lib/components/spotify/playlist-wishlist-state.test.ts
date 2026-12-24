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
