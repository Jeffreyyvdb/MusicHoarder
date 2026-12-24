import { parse, type AST } from 'svelte/compiler';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { DirectoryMatchNode } from '#lib/api-client.ts';
import { repeatModeAnnouncement } from '#lib/announcements.ts';
import type { RepeatMode } from '#lib/stores/player.svelte.ts';
import DirectoryTreeRow from './directories/DirectoryTreeRow.svelte';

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
  previewSong: null as { id: number; streamUrl: string } | null,
  previewStatus: 'idle' as 'idle' | 'loading' | 'playing' | 'error',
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
    | 'failed'
};

vi.mock('#lib/stores/inbox-preview.svelte.ts', () => ({
  inboxPreviewStore: {
    get currentSong() {
      return mockState.previewSong;
    },
    get status() {
      return mockState.previewStatus;
    },
    errorMessage: null
  }
}));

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

const { default: MiniPlayer } = await import('./MiniPlayer.svelte');
const { default: SongTransport } = await import('./file-browser/SongTransport.svelte');
const { default: InboxPreviewButton } = await import('./v2/inbox/InboxPreviewButton.svelte');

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

describe('Toggle primitives and binary controls ARIA name/state contract', () => {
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

  it('InboxPreviewButton omits aria-pressed and aligns dynamic Preview/Pause aria-label with visible text (SC 2.5.3)', () => {
    const song = {
      id: 99,
      title: 'Night Drive',
      artist: 'The Neon Echoes',
      album: 'Night Tapes',
      streamUrl: '/api/songs/99/stream'
    };

    mockState.previewSong = null;
    mockState.previewStatus = 'idle';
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

    mockState.previewSong = song;
    mockState.previewStatus = 'playing';
    const playingBody = render(InboxPreviewButton, { props: { song } }).body;
    const playingBtn = playingBody.match(
      /<button\b([^>]*)aria-label="([^"]+)"([^>]*)>([\s\S]*?)<\/button>/
    );
    expect(playingBtn).not.toBeNull();
    const [, playingBefore, playingLabel, playingAfter, playingInner] = playingBtn!;
    const playingAttrs = `${playingBefore} ${playingAfter}`;
    const playingVisible = textFromHtml(playingInner);
    expect(playingAttrs).not.toContain('aria-pressed');
    expect(playingVisible).toBe('Pause');
    expect(playingLabel).toBe('Pause preview of Night Drive');
    expect(playingLabel.toLowerCase().startsWith(playingVisible.toLowerCase())).toBe(true);
  });
});
