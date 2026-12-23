import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import type { DirectoryMatchNode, SpotifyApiTrack } from '#lib/api-client.ts';
import ThemeToggle from '#lib/components/ThemeToggle.svelte';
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
const { default: DirectoryTreeRow } =
  await import('#lib/components/directories/DirectoryTreeRow.svelte');
const { default: FeatureSetupNotice } =
  await import('#lib/components/settings/FeatureSetupNotice.svelte');
const { default: SongTransport } =
  await import('#lib/components/file-browser/SongTransport.svelte');
const { default: SongTransportSpeedMenu } =
  await import('#lib/components/file-browser/SongTransportSpeedMenu.svelte');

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

describe('DirectoryTreeRow disclosure accessibility', () => {
  it('omits aria-controls on collapsed folder toggle buttons', () => {
    const node: DirectoryMatchNode = {
      name: 'Albums',
      path: '/music/Albums',
      total: 4,
      matched: 4,
      needsReview: 0,
      failed: 0,
      pending: 0,
      done: 4,
      matchedPct: 100,
      notMatched: 0,
      sizeBytes: 0,
      expectedLow: false,
      directFileCount: 4,
      children: []
    };

    const { body } = render(DirectoryTreeRow, { props: { node } });
    const buttonMatch = body.match(/<button\b[^>]*aria-expanded="false"[^>]*>/);
    expect(buttonMatch).not.toBeNull();
    expect(buttonMatch![0]).not.toContain('aria-controls=');
  });
});

describe('FeatureSetupNotice disclosure accessibility', () => {
  it('omits aria-controls while Technical details is collapsed', () => {
    const { body } = render(FeatureSetupNotice, {
      props: {
        title: 'AI grading disabled',
        description: 'Configure an API key to enable AI grading.',
        technicalDetails: 'MUSICHOARDER_OPENAI_API_KEY'
      }
    });

    const triggerMatch = body.match(/<button\b[^>]*aria-expanded="false"[^>]*>/);
    expect(triggerMatch).not.toBeNull();
    expect(triggerMatch![0]).not.toContain('aria-controls=');
    expect(body).not.toContain('MUSICHOARDER_OPENAI_API_KEY');
  });
});

describe('SongTransport lazy speed menu fallback accessibility', () => {
  it('renders reactive aria-expanded="false" without aria-busy when idle and starts aria-label with visible 1× text', () => {
    const { body } = render(SongTransport, {
      props: {
        isActive: false,
        isPlaying: false,
        speedAlways: true,
        fallbackDuration: 180,
        onPlayToggle: () => {},
        onSeek: () => {}
      }
    });

    const speedButton = body.match(
      /<button\b[^>]*title="Playback speed"[^>]*>([\s\S]*?)<\/button>/
    );
    expect(speedButton).not.toBeNull();
    expect(speedButton![0]).toContain('aria-haspopup="menu"');
    expect(speedButton![0]).toContain('aria-expanded="false"');
    expect(speedButton![0]).not.toContain('aria-busy=');
    expect(speedButton![0]).toContain('aria-label="1× (Normal), Playback speed"');
    expect(speedButton![1].trim()).toBe('1×');
  });

  it('aligns SongTransportSpeedMenu accessible names with visible speed text at 1× and 1.25×', () => {
    for (const [rate, expectedLabel] of [
      [1, '1× (Normal), Playback speed'],
      [1.25, '1.25×, Playback speed']
    ] as const) {
      const playback = {
        playbackRate: rate,
        speedAdjustable: true,
        setPlaybackRate: vi.fn()
      };
      const menuHtml = render(SongTransportSpeedMenu, {
        props: { open: false, playback: playback as never }
      }).body;
      const menuButton = menuHtml.match(
        /<button\b[^>]*title="Playback speed"[^>]*>([\s\S]*?)<\/button>/
      );
      expect(menuButton).not.toBeNull();
      expect(menuButton![0]).toContain(`aria-label="${expectedLabel}"`);
      expect(menuButton![1].trim()).toBe(`${rate}×`);
      expect(expectedLabel.startsWith(menuButton![1].trim())).toBe(true);
    }
  });
});
