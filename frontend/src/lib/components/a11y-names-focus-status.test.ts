import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { parse, type AST } from 'svelte/compiler';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { mediaFocusRingClass } from '#lib/utils.ts';
import type {
  AlbumSummary,
  ApiSong,
  DirectoryMatchNode,
  ProviderCategoryDto
} from '#lib/api-client.ts';
import { formatCount } from '#lib/formatters.ts';
import { repeatModeAnnouncement } from '#lib/announcements.ts';
import type { InboxPreviewStatus } from '#lib/stores/inbox-preview.svelte.ts';
import type { PlayerSong, RepeatMode } from '#lib/stores/player.svelte.ts';
import DirectoryTreeRow from './directories/DirectoryTreeRow.svelte';
import { FavouriteButton } from './ui/favourite-button/index.ts';
import VideoControlBar from './file-browser/VideoControlBar.svelte';

const mockState = {
  isMobile: false,
  deviceLine: null as string | null,
  isRemote: false,
  showsSession: false,
  hasOtherDevices: false,
  place: 'iPhone',
  currentSong: {
    id: 42,
    title: 'Midnight Drive',
    artist: 'The Neon Echoes',
    album: 'Night Tapes',
    coverUrl: null
  } as {
    id: number;
    title: string;
    artist: string;
    album?: string;
    coverUrl?: string | null;
  } | null,
  currentTime: 65,
  duration: 210,
  volume: 0.75,
  isPlaying: true,
  isPanelMounted: false,
  isMiniPlayerDismissed: false,
  isCurrentSongLiked: false,
  shuffle: false,
  shuffleAvailable: true,
  repeat: 'off' as RepeatMode,
  repeatAvailable: true,
  speedAdjustable: false,
  playbackRate: 1,
  playbackStatus: 'playing' as
    | 'playing'
    | 'paused'
    | 'loading'
    | 'buffering'
    | 'reconnecting'
    | 'failed',
  inboxPreviewSong: null as PlayerSong | null,
  inboxPreviewStatus: 'idle' as InboxPreviewStatus,
  inboxPreviewError: null as string | null
};

vi.mock('$app/navigation', () => ({
  goto: vi.fn()
}));

vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/library?artist=The+Neon+Echoes'),
    data: {}
  }
}));

vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return mockState.isMobile;
    }
  }
}));

vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: {
    setDownloadedCheck: () => {},
    get currentSong() {
      return mockState.currentSong;
    },
    get isPanelMounted() {
      return mockState.isPanelMounted;
    },
    get isMiniPlayerDismissed() {
      return mockState.isMiniPlayerDismissed;
    },
    get playbackStatus() {
      return mockState.playbackStatus;
    },
    get currentTime() {
      return mockState.currentTime;
    },
    get duration() {
      return mockState.duration;
    },
    get volume() {
      return mockState.volume;
    },
    get isPlaying() {
      return mockState.isPlaying;
    },
    get hasNext() {
      return true;
    },
    get hasPrevious() {
      return true;
    },
    get trackStep() {
      return 0;
    },
    get shuffle() {
      return mockState.shuffle;
    },
    get shuffleAvailable() {
      return mockState.shuffleAvailable;
    },
    get repeat() {
      return mockState.repeat;
    },
    get repeatAvailable() {
      return mockState.repeatAvailable;
    },
    get speedAdjustable() {
      return mockState.speedAdjustable;
    },
    get playbackRate() {
      return mockState.playbackRate;
    },
    togglePlay: vi.fn(),
    playNext: vi.fn(),
    playPrevious: vi.fn(),
    toggleShuffle: vi.fn(),
    cycleRepeat: vi.fn(),
    seek: vi.fn(),
    setVolume: vi.fn(),
    toggleMute: vi.fn(),
    dismissMiniPlayer: vi.fn(),
    restoreMiniPlayer: vi.fn(),
    shuffleFor: vi.fn(() => false)
  }
}));

vi.mock('#lib/stores/playback-sync.svelte.ts', () => ({
  playbackSync: {
    get line() {
      return mockState.deviceLine;
    },
    get activeKind() {
      return 'phone';
    },
    get isRemote() {
      return mockState.isRemote;
    },
    get showsSession() {
      return mockState.showsSession;
    },
    get hasOtherDevices() {
      return mockState.hasOtherDevices;
    },
    get place() {
      return mockState.place;
    }
  }
}));

const mockSongsById = new Map<number, { id: number; likedAtUtc?: string | null }>();

vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    songsById: mockSongsById,
    likedAtOf: (song?: { likedAtUtc?: string | null }) =>
      song && 'likedAtUtc' in song
        ? (song.likedAtUtc ?? null)
        : mockState.isCurrentSongLiked
          ? '2026-01-01T00:00:00Z'
          : null,
    playStatsOf: () => ({ playCount: 0, lastPlayedAtUtc: null }),
    toggleLike: vi.fn()
  }
}));

vi.mock('#lib/stores/inbox-preview.svelte.ts', () => ({
  inboxPreviewStore: {
    get currentSong() {
      return mockState.inboxPreviewSong;
    },
    get status() {
      return mockState.inboxPreviewStatus;
    },
    get errorMessage() {
      return mockState.inboxPreviewError;
    },
    toggle: vi.fn(),
    stop: vi.fn()
  }
}));

const { default: MiniPlayer } = await import('./MiniPlayer.svelte');
const { default: SongTransport } = await import('./file-browser/SongTransport.svelte');
const { default: InboxPreviewButton } = await import('./v2/inbox/InboxPreviewButton.svelte');
const { default: ProviderModulesPanel } = await import('./settings/ProviderModulesPanel.svelte');
const { default: LibraryArtistDetailV2 } = await import('./v2/LibraryArtistDetailV2.svelte');

function isAriaHidden(element: AST.RegularElement): boolean {
  return element.attributes.some(
    (attr) =>
      attr.type === 'Attribute' &&
      attr.name === 'aria-hidden' &&
      Array.isArray(attr.value) &&
      attr.value.length === 1 &&
      attr.value[0]?.type === 'Text' &&
      attr.value[0].data === 'true'
  );
}

function collectVisibleText(nodes: AST.Fragment['nodes'], parts: string[]): void {
  for (const node of nodes) {
    if (node.type === 'Text') {
      parts.push(node.data);
    } else if (node.type === 'RegularElement' && !isAriaHidden(node)) {
      collectVisibleText(node.fragment.nodes, parts);
    }
  }
}

/**
 * Computes the plain accessible text inside an HTML fragment by parsing the markup
 * with `svelte/compiler`, skipping comments and `aria-hidden="true"` subtrees,
 * and normalizing whitespace.
 */
function textFromHtml(fragment: string): string {
  const ast = parse(fragment, { modern: true });
  const parts: string[] = [];
  collectVisibleText(ast.fragment.nodes, parts);
  return parts.join(' ').replace(/\s+/g, ' ').trim();
}

describe('MiniPlayer accessible names, phrasing markup, and slider focus rings', () => {
  beforeEach(() => {
    mockState.isMobile = false;
    mockState.deviceLine = null;
    mockState.isRemote = false;
    mockState.showsSession = false;
    mockState.hasOtherDevices = false;
    mockState.currentTime = 65;
    mockState.duration = 210;
    mockState.isPanelMounted = false;
    mockState.isMiniPlayerDismissed = false;
    mockState.isCurrentSongLiked = false;
    mockSongsById.clear();
    mockState.playbackStatus = 'playing';
    mockState.currentSong = {
      id: 42,
      title: 'Midnight Drive',
      artist: 'The Neon Echoes',
      album: 'Night Tapes',
      coverUrl: null
    };
  });

  it('desktop opener starts its accessible name with the visible song title, uses phrasing spans inside button, and includes the open action', () => {
    mockState.isMobile = false;
    const { body } = render(MiniPlayer);

    const openerMatch = body.match(/<button\b[^>]*data-mh-np-opener[^>]*>([\s\S]*?)<\/button>/);
    expect(openerMatch).not.toBeNull();
    const [fullTag, inner] = openerMatch!;

    expect(fullTag).not.toContain('aria-label="Open now playing"');
    expect(inner).toContain('<span data-mh-lcd');
    expect(inner).not.toContain('<div data-mh-lcd');
    expect(inner).not.toContain('<p ');

    const accessibleName = textFromHtml(inner);
    expect(accessibleName.startsWith('Midnight Drive')).toBe(true);
    expect(accessibleName).toContain('The Neon Echoes — Night Tapes');
    expect(accessibleName).toContain('Open now playing');
  });

  it('mobile local opener starts its accessible name with the visible song title and includes the open action', () => {
    mockState.isMobile = true;
    mockState.deviceLine = null;
    const { body } = render(MiniPlayer);

    const openerMatch = body.match(/<button\b[^>]*data-mh-np-opener[^>]*>([\s\S]*?)<\/button>/);
    expect(openerMatch).not.toBeNull();
    const [fullTag, inner] = openerMatch!;

    expect(fullTag).not.toContain('aria-label="Open now playing"');
    const accessibleName = textFromHtml(inner);
    expect(accessibleName.startsWith('Midnight Drive')).toBe(true);
    expect(accessibleName).toContain('The Neon Echoes');
    expect(accessibleName).toContain('Open now playing');
  });

  it('mobile remote-device opener starts its aria-label with the visible song title instead of "Open now playing:"', () => {
    mockState.isMobile = true;
    mockState.deviceLine = 'Playing on iPhone';
    mockState.isRemote = true;
    const { body } = render(MiniPlayer);

    const buttons = [...body.matchAll(/<button\b[^>]*data-mh-np-opener[^>]*>[\s\S]*?<\/button>/g)];
    const accessibleOpener = buttons.find((m) => !m[0].includes('aria-hidden="true"'));
    expect(accessibleOpener).toBeDefined();

    const ariaLabelMatch = accessibleOpener![0].match(/aria-label="([^"]+)"/);
    expect(ariaLabelMatch).not.toBeNull();
    expect(ariaLabelMatch![1].startsWith('Midnight Drive')).toBe(true);
    expect(ariaLabelMatch![1]).toContain('The Neon Echoes');
    expect(ariaLabelMatch![1]).toContain('Open now playing');
  });

  it('desktop seek and volume sliders apply mediaFocusRingClass and volume highlights fill and scales resting thumb on focus-visible', () => {
    mockState.isMobile = false;
    const { body } = render(MiniPlayer);

    const seekSlider = body.match(/<div\b[^>]*aria-label="Seek"[^>]*>/);
    expect(seekSlider).not.toBeNull();
    expect(seekSlider![0]).not.toContain('focus-visible:outline-hidden');
    for (const token of mediaFocusRingClass.split(' ')) {
      expect(seekSlider![0]).toContain(token);
    }

    const volumeSlider = body.match(
      /<div\b[^>]*aria-label="Volume"[^>]*>([\s\S]*?)<\/div>\s*<\/div>\s*<\/div>/
    );
    expect(volumeSlider).not.toBeNull();
    const [volumeRoot, volumeInner] = volumeSlider!;
    expect(volumeRoot).not.toContain('focus-visible:outline-hidden');
    for (const token of mediaFocusRingClass.split(' ')) {
      expect(volumeRoot).toContain(token);
    }
    expect(volumeInner).toContain('group-focus-visible:bg-primary');
    expect(volumeInner).toContain('group-focus-visible:scale-125');
    expect(volumeInner).not.toContain('opacity-0');
  });

  it('seek slider announces 0:00 at track start and exposes aria-disabled when seeking is unavailable', () => {
    mockState.isMobile = false;
    mockState.currentTime = 0;
    mockState.duration = 225;
    const seekable = render(MiniPlayer).body;

    const seekableSlider = seekable.match(/<div\b[^>]*aria-label="Seek"[^>]*>/);
    expect(seekableSlider).not.toBeNull();
    expect(seekableSlider![0]).toContain('aria-valuetext="0:00 of 3:45"');
    expect(seekableSlider![0]).not.toContain('aria-disabled=');

    mockState.currentTime = 0;
    mockState.duration = 0;
    const unseekable = render(MiniPlayer).body;

    const disabledSlider = unseekable.match(/<div\b[^>]*aria-label="Seek"[^>]*>/);
    expect(disabledSlider).not.toBeNull();
    expect(disabledSlider![0]).toContain('aria-valuetext="0:00 of —"');
    expect(disabledSlider![0]).toContain('aria-disabled="true"');
  });

  it('renders the mobile floating restore pill with 44px target, glass chrome, focus-ring, 24px cover, live equalizer, and accessible track label', () => {
    mockState.isMobile = true;
    mockState.isMiniPlayerDismissed = true;
    mockState.playbackStatus = 'playing';
    const { body } = render(MiniPlayer);

    const pillMatch = body.match(
      /<button\b[^>]*data-mh-mini-restore="compact"[^>]*>([\s\S]*?)<\/button>/
    );
    expect(pillMatch).not.toBeNull();
    const [fullTag, inner] = pillMatch!;

    expect(fullTag).toContain('aria-label="Show player, Midnight Drive by The Neon Echoes"');
    expect(fullTag).toContain('mh-glass');
    expect(fullTag).toContain('mh-chrome');
    expect(fullTag).toContain('min-h-11');
    expect(fullTag).toContain('min-w-11');
    expect(fullTag).toContain('focus-ring');
    expect(fullTag).not.toContain('focus-visible:outline-hidden');
    expect(fullTag).toContain('bottom-(--mh-player-bottom)');
    expect(inner).toContain('width: 24px; height: 24px');
    expect(inner).toContain('mh-eq is-playing');
    expect(textFromHtml(inner)).toBe('Show player');

    mockState.playbackStatus = 'paused';
    const pausedBody = render(MiniPlayer).body;
    expect(pausedBody).toContain('data-mh-mini-restore="compact"');
    expect(pausedBody).not.toContain('mh-eq is-playing');
  });

  it('renders the desktop floating restore pill with thumbnail, Show player trigger, and quick play/pause button', () => {
    mockState.isMobile = false;
    mockState.isMiniPlayerDismissed = true;
    mockState.playbackStatus = 'playing';
    const { body } = render(MiniPlayer);

    expect(body).toContain('data-mh-mini-restore="wide"');
    expect(body).toContain('role="group"');
    expect(body).toContain('mh-glass');
    expect(body).toContain('mh-chrome');

    const triggerMatch = body.match(
      /<button\b[^>]*data-mh-mini-restore-trigger[^>]*>([\s\S]*?)<\/button>/
    );
    expect(triggerMatch).not.toBeNull();
    expect(triggerMatch![0]).toContain(
      'aria-label="Show player, Midnight Drive by The Neon Echoes"'
    );
    expect(triggerMatch![0]).toContain('focus-ring');
    expect(triggerMatch![1]).toContain('width: 24px; height: 24px');
    expect(textFromHtml(triggerMatch![1])).toBe('Show player');

    const toggleMatch = body.match(
      /<button\b[^>]*data-mh-mini-restore-toggle[^>]*>[\s\S]*?<\/button>/
    );
    expect(toggleMatch).not.toBeNull();
    expect(toggleMatch![0]).toContain('focus-ring');
    expect(toggleMatch![0]).toContain('aria-label="Pause"');
  });

  it('hides the restore pill when playback stops or when Now Playing is mounted', () => {
    mockState.isMobile = true;
    mockState.isMiniPlayerDismissed = true;

    mockState.currentSong = null;
    expect(render(MiniPlayer).body).not.toContain('data-mh-mini-restore');

    mockState.currentSong = {
      id: 42,
      title: 'Midnight Drive',
      artist: 'The Neon Echoes',
      album: 'Night Tapes',
      coverUrl: null
    };
    mockState.isPanelMounted = true;
    expect(render(MiniPlayer).body).not.toContain('data-mh-mini-restore');
  });
});

describe('DirectoryTreeRow accessible names and status text', () => {
  const sampleNode: DirectoryMatchNode = {
    name: 'Albums',
    path: '/music/Albums',
    total: 20,
    matched: 14,
    notMatched: 6,
    done: 10,
    needsReview: 2,
    failed: 1,
    pending: 3,
    matchedPct: 70,
    sizeBytes: 1024,
    directFileCount: 5,
    expectedLow: false,
    children: []
  };

  it('hides the decorative 5-segment status bar from screen readers and exposes in-library, matched, and queued counts as sr-only text', () => {
    const { body } = render(DirectoryTreeRow, {
      props: { node: sampleNode }
    });

    // Decorative bar has aria-hidden="true" alongside its hover tooltip.
    expect(body).toMatch(
      /<span\b[^>]*aria-hidden="true"[^>]*title="in library 10 · matched 4 · review 2 · failed 1 · queued 3"/
    );

    // Equivalent sr-only summary exposes written, matchedNotWritten, and pending without duplicating review/failed.
    const srSummaryMatch = body.match(/<span class="sr-only">([\s\S]*?in library[\s\S]*?)<\/span>/);
    expect(srSummaryMatch).not.toBeNull();
    const summaryText = srSummaryMatch![1].replace(/\s+/g, ' ').trim();
    expect(summaryText).toBe('10 in library, 4 matched, 3 queued');
    expect(summaryText).not.toContain('review');
    expect(summaryText).not.toContain('failed');

    // Visible badges for review and failed remain present in the row.
    expect(body).toContain('2 review');
    expect(body).toContain('1 failed');
  });

  it('starts the desktop enrich button accessible name with "Add to library" in idle state and "Failed" in error state', () => {
    const { body } = render(DirectoryTreeRow, {
      props: { node: sampleNode }
    });

    const enrichButton = body.match(
      /<button\b[^>]*aria-label="Add to library: Albums"[^>]*>([\s\S]*?)<\/button>/
    );
    expect(enrichButton).not.toBeNull();
    expect(textFromHtml(enrichButton![1])).toBe('Add to library');

    // Error state label starts with "Failed" matching the visible "Failed" text.
    const source = readFileSync(
      resolve(import.meta.dirname, 'directories/DirectoryTreeRow.svelte'),
      'utf8'
    );
    expect(source).toContain('`Failed: retry adding ${name} to library`');
    expect(source).toContain('`Add to library: ${name}`');
  });

  it('uses shared Spinner with role="status" while enriching and pairs AlertCircle with sr-only text', () => {
    const { body } = render(DirectoryTreeRow, {
      props: { node: sampleNode, enrichingPaths: new Set([sampleNode.path]) }
    });

    expect(body).toContain('role="status"');
    expect(body).toContain('aria-label="Adding…"');

    const source = readFileSync(
      resolve(import.meta.dirname, 'directories/DirectoryTreeRow.svelte'),
      'utf8'
    );
    expect(source).not.toContain('<Loader2 class="text-primary size-4 animate-spin" aria-label=');
    expect(source).not.toContain('<AlertCircle class="text-destructive-text size-4" aria-label=');
    expect(source).toContain('<Spinner class="text-primary" aria-label={enrichLabel} />');
    expect(source).toContain(
      '<AlertCircle class="text-destructive-text size-4" aria-hidden="true" />'
    );
    expect(source).toContain('{enrichLabel}');
  });

  it('hides AlbumPage TriangleAlert and Clock icons with aria-hidden and renders sr-only labels', () => {
    const source = readFileSync(
      resolve(import.meta.dirname, 'file-browser/AlbumPage.svelte'),
      'utf8'
    );
    expect(source).not.toMatch(/<TriangleAlert\b[^>]*\baria-label=/);
    expect(source).not.toMatch(/<Clock\b[^>]*\baria-label=/);
    expect(source).toMatch(
      /<TriangleAlert\b[^>]*aria-hidden="true"[^>]*\/>\s*<span[\s\S]*?class="sr-only"[\s\S]*?>[\s\S]*?· Sources disagree on length\s*<\/span\s*>/
    );
    expect(source).toMatch(
      /<Clock\b[^>]*aria-hidden="true"[^>]*\/>\s*<span[\s\S]*?class="sr-only"[\s\S]*?>\s*Duration\s*<\/span\s*>/
    );
  });

  it('renders non-expandable leaf folders inside a div without a row button or aria-expanded, while keeping expandable folders as buttons', () => {
    const leafNode: DirectoryMatchNode = {
      ...sampleNode,
      name: 'EmptyFolder',
      path: '/music/EmptyFolder',
      total: 0,
      matched: 0,
      notMatched: 0,
      done: 0,
      needsReview: 0,
      failed: 0,
      pending: 0,
      matchedPct: 0,
      directFileCount: 0,
      children: []
    };

    const { body: leafBody } = render(DirectoryTreeRow, {
      props: { node: leafNode }
    });

    expect(leafBody).toContain('EmptyFolder');
    expect(leafBody).not.toContain('aria-expanded=');
    expect(leafBody).not.toMatch(/<button\b[^>]*>[\s\S]*?EmptyFolder[\s\S]*?<\/button>/);
    expect(leafBody).toMatch(
      /<div\b[^>]*class="[^"]*cursor-default[^"]*"[^>]*style="--depth:\s*0;?"[^>]*>[\s\S]*?EmptyFolder/
    );
    expect(leafBody).not.toMatch(/<div\b[^>]*focus-ring-inset[^>]*>[\s\S]*?EmptyFolder/);

    // Expandable via directFileCount > 0 renders a native button with aria-expanded="false".
    const { body: expandableFilesBody } = render(DirectoryTreeRow, {
      props: { node: sampleNode }
    });
    expect(expandableFilesBody).toMatch(
      /<button\b[^>]*type="button"[^>]*aria-expanded="false"[^>]*>[\s\S]*?Albums[\s\S]*?<\/button>/
    );

    // Expandable via child folders (directFileCount === 0, children.length > 0) also renders a button.
    const parentNode: DirectoryMatchNode = {
      ...leafNode,
      name: 'ParentFolder',
      path: '/music/ParentFolder',
      children: [leafNode]
    };
    const { body: expandableChildrenBody } = render(DirectoryTreeRow, {
      props: { node: parentNode }
    });
    expect(expandableChildrenBody).toMatch(
      /<button\b[^>]*type="button"[^>]*aria-expanded="false"[^>]*>[\s\S]*?ParentFolder[\s\S]*?<\/button>/
    );
  });
});

describe('Semantic ARIA patterns across catalog, settings, and Spotify components', () => {
  it('CatalogTrackRows hides the visual E badge glyph and exposes Explicit via sr-only', () => {
    const source = readFileSync(
      resolve(import.meta.dirname, 'catalog/CatalogTrackRows.svelte'),
      'utf8'
    );

    expect(source).not.toContain('aria-label="Explicit"');
    expect(source).toContain(
      '<span aria-hidden="true">E</span><span class="sr-only">Explicit</span>'
    );
  });

  it('CatalogAlbumPage and CatalogArtistPage use role="status" with sr-only loading text, and YourLibraryV2 uses SkeletonRegion', () => {
    const cases = [
      { file: 'catalog/CatalogAlbumPage.svelte', label: 'Loading album' },
      { file: 'catalog/CatalogArtistPage.svelte', label: 'Loading artist' }
    ];

    for (const { file, label } of cases) {
      const source = readFileSync(resolve(import.meta.dirname, file), 'utf8');
      expect(source).not.toContain(`aria-label="${label}"`);
      expect(source).toContain('role="status"');
      expect(source).toContain(`<span class="sr-only">${label}</span>`);
    }

    const yourLibrary = readFileSync(
      resolve(import.meta.dirname, 'v2/YourLibraryV2.svelte'),
      'utf8'
    );
    expect(yourLibrary).not.toContain('aria-label="Loading library"');
    expect(yourLibrary).not.toContain('aria-busy="true"');
    expect(yourLibrary).toContain('<SkeletonRegion');
  });

  it('InstanceSettingsCard and YouTubeCookiesCard use the shared Spinner primitive instead of raw aria-labeled Loader2', () => {
    for (const file of [
      'settings/InstanceSettingsCard.svelte',
      'settings/YouTubeCookiesCard.svelte'
    ]) {
      const source = readFileSync(resolve(import.meta.dirname, file), 'utf8');
      expect(source).toContain('<Spinner ');
      expect(source).not.toMatch(/<Loader2\b[^>]*aria-label=/);
    }
  });

  it('spotify/+page.svelte and PlaylistDetailView.svelte hide Clock icons and expose Duration via sr-only', () => {
    for (const file of [
      '../../routes/(app)/spotify/+page.svelte',
      'spotify/PlaylistDetailView.svelte'
    ]) {
      const source = readFileSync(resolve(import.meta.dirname, file), 'utf8');
      expect(source).not.toContain('aria-label="Duration"');
      expect(source).toContain('<Clock class="inline size-3.5" aria-hidden="true" />');
      expect(source).toMatch(/<span class="sr-only"\s*>\s*Duration\s*<\/span\s*>/);
    }
  });
});

describe('InstanceSettingsCard remove/undo button accessibility', () => {
  it('omits aria-pressed and aligns aria-label with visible Remove/Undo text', () => {
    const source = readFileSync(
      resolve(import.meta.dirname, 'settings/InstanceSettingsCard.svelte'),
      'utf8'
    );

    const removeSnippet = source.match(/\{#snippet remove\(\)\}([\s\S]*?)\{\/snippet\}/);
    expect(removeSnippet).not.toBeNull();
    const snippetBody = removeSnippet![1];

    expect(snippetBody).not.toContain('aria-pressed');
    expect(snippetBody).toContain('`Undo removing ${labelOf(s.key)}`');
    expect(snippetBody).toContain('`Remove saved ${labelOf(s.key)}`');
    expect(snippetBody).toContain("{draft.clear ? 'Undo' : 'Remove'}");
  });
});

describe('Toggle primitives and binary controls ARIA name/state contract', () => {
  it('FavouriteButton renders a native button with data-slot="button", static aria-label="Favourite", and dynamic aria-pressed', () => {
    const unliked = render(FavouriteButton, { props: { liked: false } }).body;
    expect(unliked).toMatch(/<button\b[^>]*data-slot="button"/);
    expect(unliked).toContain('aria-label="Favourite"');
    expect(unliked).toContain('aria-pressed="false"');
    expect(unliked).toContain('title="Add to favourites"');
    expect(unliked).not.toContain('aria-label="Add to favourites"');
    expect(unliked).not.toContain('aria-label="Remove from favourites"');
    expect(unliked).toMatch(
      /<button\b[^>]*data-slot="button"[^>]*>[\s\S]*?<svg\b[^>]*aria-hidden="true"/
    );

    const liked = render(FavouriteButton, { props: { liked: true } }).body;
    expect(liked).toMatch(/<button\b[^>]*data-slot="button"/);
    expect(liked).toContain('aria-label="Favourite"');
    expect(liked).toContain('aria-pressed="true"');
    expect(liked).toContain('title="Remove from favourites"');
    expect(liked).not.toContain('aria-label="Remove from favourites"');
  });

  it('MiniPlayer desktop favourite button uses FavouriteButton with static aria-label="Favourite" and dynamic aria-pressed', () => {
    mockState.isMobile = false;
    mockState.isPanelMounted = false;
    mockState.isMiniPlayerDismissed = false;
    mockState.currentSong = {
      id: 42,
      title: 'Midnight Drive',
      artist: 'The Neon Echoes',
      album: 'Night Tapes',
      coverUrl: null
    };
    mockSongsById.clear();
    mockSongsById.set(42, { id: 42 });

    mockState.isCurrentSongLiked = false;
    const unlikedBody = render(MiniPlayer).body;
    const unlikedFav = unlikedBody.match(/<button\b[^>]*aria-label="Favourite"[^>]*>/);
    expect(unlikedFav).not.toBeNull();
    expect(unlikedFav![0]).toContain('data-slot="button"');
    expect(unlikedFav![0]).toContain('aria-pressed="false"');
    expect(unlikedBody).not.toContain('aria-label="Add to favourites"');
    expect(unlikedBody).not.toContain('aria-label="Remove from favourites"');

    mockState.isCurrentSongLiked = true;
    const likedBody = render(MiniPlayer).body;
    const likedFav = likedBody.match(/<button\b[^>]*aria-label="Favourite"[^>]*>/);
    expect(likedFav).not.toBeNull();
    expect(likedFav![0]).toContain('data-slot="button"');
    expect(likedFav![0]).toContain('aria-pressed="true"');
    expect(likedBody).not.toContain('aria-label="Remove from favourites"');
  });

  it('TrackPanel and TrackList use shared FavouriteButton and preserve hardware skin selector compatibility', () => {
    for (const file of ['file-browser/TrackPanel.svelte', 'file-browser/TrackList.svelte']) {
      const source = readFileSync(resolve(import.meta.dirname, file), 'utf8');
      expect(source).toContain('<FavouriteButton');
      expect(source).not.toContain(
        "aria-label={isLiked ? 'Remove from favourites' : 'Add to favourites'}"
      );
    }

    const appSkinCss = readFileSync(
      resolve(import.meta.dirname, '../hardware/app-skin.css'),
      'utf8'
    );
    expect(appSkinCss).toContain(
      "[data-mh-console-like] > [data-slot='button'][aria-pressed='true']"
    );
  });

  it('VideoControlBar keeps static aria-label="Picture-in-picture" with aria-pressed={pip.active}', () => {
    const baseProps = {
      expanded: false,
      visible: true,
      isCurrent: true,
      playing: true,
      fallbackDuration: 180,
      duration: 180,
      previewSrc: '',
      offsetS: 0,
      lyrics: null,
      onToggleFullscreen: null,
      onTogglePlayback: vi.fn(),
      onScrub: vi.fn()
    };

    const inactive = render(VideoControlBar, {
      props: {
        ...baseProps,
        pip: { active: false, toggle: vi.fn(() => Promise.resolve()) }
      }
    }).body;
    const inactivePip = inactive.match(/<button\b[^>]*aria-label="Picture-in-picture"[^>]*>/);
    expect(inactivePip).not.toBeNull();
    expect(inactivePip![0]).toContain('aria-pressed="false"');

    const active = render(VideoControlBar, {
      props: {
        ...baseProps,
        pip: { active: true, toggle: vi.fn(() => Promise.resolve()) }
      }
    }).body;
    const activePip = active.match(/<button\b[^>]*aria-label="Picture-in-picture"[^>]*>/);
    expect(activePip).not.toBeNull();
    expect(activePip![0]).toContain('aria-pressed="true"');
    expect(active).not.toContain('Exit picture-in-picture');
  });

  it('YourLibraryV2 compact search button uses static aria-label="Search library" with disclosureProps and no aria-pressed', () => {
    const source = readFileSync(resolve(import.meta.dirname, 'v2/YourLibraryV2.svelte'), 'utf8');
    const searchBlock = source.match(/\{#if compact\}([\s\S]*?)\{\/if\}/);
    expect(searchBlock).not.toBeNull();
    const markup = searchBlock![1];

    expect(markup).toContain('aria-label="Search library"');
    expect(markup).toContain('{...disclosureProps(compactSearchOpen, searchFieldId)}');
    expect(markup).not.toContain('aria-pressed');
    expect(markup).not.toContain('Close search');
  });

  it('SourcesSection Spotify Client Secret toggle omits aria-pressed and starts aria-label with visible Show/Hide text', () => {
    const source = readFileSync(
      resolve(import.meta.dirname, 'settings/SourcesSection.svelte'),
      'utf8'
    );
    const secretButton = source.match(
      /<Button\b[\s\S]*?showSecret = !showSecret[\s\S]*?<\/Button>/
    );
    expect(secretButton).not.toBeNull();
    const markup = secretButton![0];

    expect(markup).not.toContain('aria-pressed');
    expect(markup).toContain(
      "aria-label={showSecret ? 'Hide Spotify Client Secret' : 'Show Spotify Client Secret'}"
    );
    expect(markup).toContain("{showSecret ? 'Hide' : 'Show'}");
  });

  it('ArtistActionsV2 and FollowingV2 omit aria-pressed on Follow/Following StableLabel buttons', () => {
    const artistActions = readFileSync(
      resolve(import.meta.dirname, 'v2/ArtistActionsV2.svelte'),
      'utf8'
    );
    const artistFollowBtn = artistActions.match(
      /<Button\b[\s\S]*?page\.toggleFollow\(\)[\s\S]*?<\/Button>/
    );
    expect(artistFollowBtn).not.toBeNull();
    expect(artistFollowBtn![0]).not.toContain('aria-pressed');
    expect(artistFollowBtn![0]).toContain("current={follow ? 'Following' : 'Follow'}");

    const followingView = readFileSync(
      resolve(import.meta.dirname, 'v2/FollowingV2.svelte'),
      'utf8'
    );
    const followingBtn = followingView.match(
      /<Button\b[\s\S]*?onclick=\{\(\) => follow\(artist\)\}[\s\S]*?<\/Button>/
    );
    expect(followingBtn).not.toBeNull();
    expect(followingBtn![0]).not.toContain('aria-pressed');
    expect(followingBtn![0]).toContain("current={following ? 'Following' : 'Follow'}");
  });

  it.each([
    { mode: 'off' as RepeatMode, expectedLabel: 'Repeat off', expectActiveAttr: false },
    { mode: 'all' as RepeatMode, expectedLabel: 'Repeat all', expectActiveAttr: true },
    { mode: 'one' as RepeatMode, expectedLabel: 'Repeat one', expectActiveAttr: true }
  ])(
    'SongTransport repeat button omits aria-pressed and exposes "$expectedLabel" for mode "$mode"',
    ({ mode, expectedLabel, expectActiveAttr }) => {
      mockState.repeat = mode;
      mockState.repeatAvailable = true;
      mockState.shuffle = false;
      mockState.shuffleAvailable = true;

      expect(repeatModeAnnouncement(mode)).toBe(expectedLabel);

      const { body } = render(SongTransport, {
        props: {
          isActive: true,
          isPlaying: true,
          fallbackDuration: 210,
          onPlayToggle: vi.fn(),
          shuffle: true
        }
      });

      const repeatBtn = body.match(
        new RegExp(`<button\\b[^>]*aria-label="${expectedLabel}"[^>]*>`)
      );
      expect(repeatBtn).not.toBeNull();
      expect(repeatBtn![0]).not.toContain('aria-pressed');
      expect(repeatBtn![0]).toContain(`title="${expectedLabel}"`);
      if (expectActiveAttr) {
        expect(repeatBtn![0]).toContain('data-active=""');
      } else {
        expect(repeatBtn![0]).not.toContain('data-active=');
      }

      // Shuffle remains a binary toggle button with static aria-label="Shuffle" and aria-pressed.
      const shuffleBtn = body.match(/<button\b[^>]*aria-label="Shuffle"[^>]*>/);
      expect(shuffleBtn).not.toBeNull();
      expect(shuffleBtn![0]).toContain('aria-pressed="false"');
    }
  );

  it('SongTransport announces repeat mode changes politely via liveAnnouncer on playback-repeat channel', () => {
    const source = readFileSync(
      resolve(import.meta.dirname, 'file-browser/SongTransport.svelte'),
      'utf8'
    );
    expect(source).toContain('playerStore.cycleRepeat()');
    expect(source).toContain('liveAnnouncer.announce(repeatModeAnnouncement(playerStore.repeat)');
    expect(source).toContain("channel: 'playback-repeat'");
  });

  it('InboxPreviewButton omits aria-pressed and aligns dynamic Preview/Pause aria-label with visible text (SC 2.5.3)', () => {
    const song = {
      id: 99,
      title: 'Night Drive',
      artist: 'The Neon Echoes',
      album: 'Night Tapes',
      streamUrl: '/api/songs/99/stream'
    };

    mockState.inboxPreviewSong = null;
    mockState.inboxPreviewStatus = 'idle';
    mockState.inboxPreviewError = null;
    const stoppedBody = render(InboxPreviewButton, { props: { song } }).body;
    const stoppedBtn = stoppedBody.match(
      /<button\b([^>]*)aria-label="([^"]+)"([^>]*)>([\s\S]*?)<\/button>/
    );
    expect(stoppedBtn).not.toBeNull();
    const [, stoppedBefore, stoppedLabel, stoppedAfter, stoppedInner] = stoppedBtn!;
    const stoppedAttrs = `${stoppedBefore} ${stoppedAfter}`;
    const stoppedVisible = textFromHtml(stoppedInner);
    expect(stoppedAttrs).not.toContain('aria-pressed');
    expect(stoppedVisible).toBe('Preview');
    expect(stoppedLabel).toBe('Preview Night Drive');
    expect(stoppedLabel.toLowerCase().startsWith(stoppedVisible.toLowerCase())).toBe(true);

    mockState.inboxPreviewSong = song;
    mockState.inboxPreviewStatus = 'loading';
    const loadingBody = render(InboxPreviewButton, { props: { song } }).body;
    const loadingBtn = loadingBody.match(
      /<button\b([^>]*)aria-label="([^"]+)"([^>]*)>([\s\S]*?)<\/button>/
    );
    expect(loadingBtn).not.toBeNull();
    const [, loadingBefore, loadingLabel, loadingAfter, loadingInner] = loadingBtn!;
    const loadingAttrs = `${loadingBefore} ${loadingAfter}`;
    expect(loadingAttrs).not.toContain('aria-pressed');
    expect(loadingAttrs).toContain('aria-busy="true"');
    expect(textFromHtml(loadingInner)).toBe('Loading');
    expect(loadingLabel).toBe('Cancel preview of Night Drive');

    mockState.inboxPreviewStatus = 'playing';
    const playingBody = render(InboxPreviewButton, { props: { song } }).body;
    const playingBtn = playingBody.match(
      /<button\b([^>]*)aria-label="([^"]+)"([^>]*)>([\s\S]*?)<\/button>/
    );
    expect(playingBtn).not.toBeNull();
    const [, playingBefore, playingLabel, playingAfter, playingInner] = playingBtn!;
    const playingAttrs = `${playingBefore} ${playingAfter}`;
    const playingVisible = textFromHtml(playingInner);
    expect(playingAttrs).not.toContain('aria-pressed');
    expect(playingAttrs).not.toContain('aria-busy');
    expect(playingVisible).toBe('Pause');
    expect(playingLabel).toBe('Pause preview of Night Drive');
    expect(playingLabel.toLowerCase().startsWith(playingVisible.toLowerCase())).toBe(true);
  });
});

describe('Button aria-label alignment with visible text (WCAG 2.2 SC 2.5.3)', () => {
  it('ProviderModulesPanel reset button starts aria-label with the contiguous visible "Reset defaults" text', () => {
    const categories: ProviderCategoryDto[] = [
      {
        id: 'enrichment',
        label: 'Enrichment',
        description: 'Metadata lookup sources.',
        supportsOrdering: true,
        providers: [
          {
            id: 'enrichment:acoustid',
            category: 'enrichment',
            displayName: 'AcoustID',
            description: 'Audio fingerprint lookup.',
            enabled: false,
            defaultEnabled: true,
            enabledOverridden: true,
            priority: 100,
            defaultPriority: 100,
            priorityOverridden: false,
            supportsOrdering: true,
            ready: true,
            readinessReason: null,
            settingsTab: null,
            settingsGroup: null,
            updatedAtUtc: null
          }
        ]
      }
    ];

    const { body } = render(ProviderModulesPanel, {
      props: {
        categories,
        onCategoriesChange: vi.fn()
      }
    });

    const resetButton = body.match(
      /<button\b[^>]*aria-label="([^"]+)"[^>]*>([\s\S]*?Reset defaults[\s\S]*?)<\/button>/
    );
    expect(resetButton).not.toBeNull();
    const [, ariaLabel, inner] = resetButton!;
    const visibleText = textFromHtml(inner);

    expect(visibleText).toBe('Reset defaults');
    expect(ariaLabel).toBe('Reset defaults for Enrichment');
    expect(ariaLabel.toLowerCase().startsWith(visibleText.toLowerCase())).toBe(true);
  });

  it.each([
    { count: 1, expectedCountLabel: formatCount(1, 'song') },
    { count: 3, expectedCountLabel: formatCount(3, 'song') },
    { count: 1200, expectedCountLabel: formatCount(1200, 'song') }
  ])(
    'LibraryArtistDetailV2 liked songs button starts aria-label with contiguous visible text for $count song(s)',
    ({ count, expectedCountLabel }) => {
      const artistName = 'The Neon Echoes';
      const songs: ApiSong[] = Array.from({ length: count }, (_, idx) => ({
        id: idx + 1,
        sourcePath: `/music/track-${idx + 1}.flac`,
        fileName: `track-${idx + 1}.flac`,
        fileSizeBytes: 1024,
        title: `Track ${idx + 1}`,
        artist: artistName,
        album: 'Night Tapes',
        duration: 180,
        likedAtUtc: '2026-01-01T00:00:00Z'
      })) as ApiSong[];

      const scopedAlbums: AlbumSummary[] = [
        {
          key: 'night-tapes',
          folderKeys: ['night-tapes'],
          nameKey: 'the neon echoes::night tapes',
          title: 'Night Tapes',
          artist: artistName,
          year: 2024,
          coverUrl: null,
          songCount: songs.length,
          songs
        } as unknown as AlbumSummary
      ];

      const { body } = render(LibraryArtistDetailV2, {
        props: {
          artistName,
          scopedAlbums,
          albumStatuses: new Map(),
          albumFilterLoading: false,
          albumFilterError: false,
          albumFilterRetrying: false,
          onRetryAlbumFilter: vi.fn(),
          albumSort: 'recent',
          onAlbumSortChange: vi.fn(),
          unreleasedOnly: false,
          onUnreleasedOnlyChange: vi.fn(),
          unreleasedActive: false,
          canFilterUnreleased: false,
          unreleasedDetail: '',
          unreleasedCount: 0,
          isLoading: false,
          libraryPending: false
        }
      });

      const likedSection = body.match(
        /<section\b[^>]*aria-labelledby="artist-liked-heading"[^>]*>([\s\S]*?)<\/section>/
      );
      expect(likedSection).not.toBeNull();

      const likedButton = likedSection![1].match(
        /<button\b[^>]*aria-label="([^"]+)"[^>]*>([\s\S]*?)<\/button>/
      );
      expect(likedButton).not.toBeNull();
      const [, ariaLabel, inner] = likedButton!;
      const visibleText = textFromHtml(inner);

      expect(visibleText).toBe(`${expectedCountLabel} By ${artistName}`);
      expect(ariaLabel).toBe(`${expectedCountLabel} by ${artistName}, play liked songs`);
      expect(ariaLabel.toLowerCase().startsWith(visibleText.toLowerCase())).toBe(true);
    }
  );
});
