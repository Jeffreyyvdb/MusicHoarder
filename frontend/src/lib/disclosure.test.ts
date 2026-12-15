import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import type { SpotifyApiTrack } from '#lib/api-client.ts';
import ThemeToggle from '#lib/components/ThemeToggle.svelte';
import { disclosureProps } from '#lib/disclosure.ts';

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
  it('omits aria-controls on both compact and wide disclosure buttons when collapsed', () => {
    const { body } = render(SpotifyTrackRow, {
      props: {
        track: makePossibleMatchTrack(),
        index: 0,
        showDateAdded: false,
        expanded: false,
        onToggleExpand: () => {}
      }
    });

    const disclosureButtons = [
      ...body.matchAll(/<button\b[^>]*aria-label="Compare with the possible match"[^>]*>/g)
    ].map((match) => match[0]);

    expect(disclosureButtons).toHaveLength(2);
    for (const buttonTag of disclosureButtons) {
      expect(buttonTag).toContain('aria-expanded="false"');
      expect(buttonTag).not.toContain('aria-controls=');
    }
    expect(body).not.toContain('aria-controls=');
    expect(body).not.toContain('Spotify vs local');
  });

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

describe('ThemeToggle disclosure accessibility', () => {
  it('omits aria-controls while the theme menu is closed', () => {
    const { body } = render(ThemeToggle);

    const buttonMatch = body.match(/<button\b[^>]*aria-label="Change theme"[^>]*>/);
    expect(buttonMatch).not.toBeNull();
    const buttonTag = buttonMatch![0];

    expect(buttonTag).toContain('aria-expanded="false"');
    expect(buttonTag).not.toContain('aria-controls=');
    expect(body).not.toContain('role="menu"');
  });
});
