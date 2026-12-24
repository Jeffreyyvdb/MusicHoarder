import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import type { SpotifyApiTrack } from '#lib/api-client.ts';
import { disclosureProps } from '#lib/disclosure.ts';

vi.mock('$app/env', () => ({
  browser: false
}));

vi.mock('$app/state', () => ({
  page: {
    data: {
      user: {
        id: 'admin-1',
        email: 'admin@example.com',
        role: 'Admin',
        isAdmin: true,
        capabilities: ['admin']
      }
    }
  }
}));

vi.mock('#lib/stores/song-detail.svelte.ts', () => ({
  songDetail: { open: vi.fn() }
}));

const { default: SpotifyTrackRow } = await import('#lib/components/spotify/SpotifyTrackRow.svelte');

function makePossibleMatchTrack(): SpotifyApiTrack {
  return {
    spotifyId: 'sp-track-1',
    title: 'Midnight City',
    artist: 'M83',
    album: "Hurry Up, We're Dreaming",
    albumArt: null,
    durationMs: 243000,
    addedAt: '2026-01-15T00:00:00Z',
    isInWishlist: false,
    libraryMatch: {
      matchStatus: 'PossibleMatch',
      matchedSongId: 42,
      matchConfidence: 0.87,
      matchedTitle: 'Midnight City (Remastered)',
      matchedArtist: 'M83',
      matchedEnrichmentStatus: 'Matched'
    }
  };
}

describe('disclosureProps', () => {
  it('omits aria-controls when collapsed and emits the target id when expanded', () => {
    expect(disclosureProps(false, 'sidebar-server-menu')).toEqual({
      'aria-expanded': false,
      'aria-controls': undefined
    });
    expect(disclosureProps(true, 'sidebar-server-menu')).toEqual({
      'aria-expanded': true,
      'aria-controls': 'sidebar-server-menu'
    });
  });
});

describe('SpotifyTrackRow disclosure accessibility', () => {
  it('links both compact and wide disclosure buttons to the mounted comparison panel when expanded', () => {
    const { body } = render(SpotifyTrackRow, {
      props: {
        track: makePossibleMatchTrack(),
        index: 0,
        showDateAdded: false,
        expanded: true,
        onToggleExpand: () => {}
      }
    });

    const disclosureButtons = [
      ...body.matchAll(/<button\b[^>]*aria-label="Hide the comparison"[^>]*>/g)
    ].map((match) => match[0]);

    expect(disclosureButtons).toHaveLength(2);
    const panelIdMatch = body.match(/<div\s+id="([^"]+)"[^>]*>[\s\S]*?Spotify vs local/);
    expect(panelIdMatch).not.toBeNull();
    const compareId = panelIdMatch![1];

    for (const buttonTag of disclosureButtons) {
      expect(buttonTag).toContain('aria-expanded="true"');
      expect(buttonTag).toContain(`aria-controls="${compareId}"`);
    }
  });
});
