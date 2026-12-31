import { readFileSync } from 'node:fs';
import { createRawSnippet } from 'svelte';
import { parse, type AST } from 'svelte/compiler';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type {
  DirectoryMatchNode,
  FailedEnrichmentItem,
  QuarantinedBuildItem,
  ScrobblingStatusResponse
} from '#lib/api-client.ts';
import type { RepeatMode } from '#lib/stores/player.svelte.ts';
import DirectoryTreeRow from './directories/DirectoryTreeRow.svelte';
import { SettingsState } from './settings/settings-state.svelte.ts';
import { Button } from './ui/button/index.ts';

const midnightDrive = {
  id: 42,
  title: 'Midnight Drive',
  artist: 'The Neon Echoes',
  album: 'Night Tapes',
  coverUrl: null
};

const mockState = {
  isMobile: false,
  deviceLine: null as string | null,
  isRemote: false,
  currentSong: midnightDrive as typeof midnightDrive | null,
  currentTime: 65,
  duration: 210,
  previewSong: null as { id: number; streamUrl: string } | null,
  previewStatus: 'idle' as 'idle' | 'loading' | 'playing' | 'error',
  isPanelMounted: false,
  isMiniPlayerDismissed: false,
  isCurrentSongLiked: false,
  repeat: 'off' as RepeatMode,
  pageUrl: new URL('http://localhost/library?artist=The+Neon+Echoes')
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

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));

vi.mock('$app/navigation', () => ({
  afterNavigate: vi.fn(),
  goto: vi.fn(),
  replaceState: vi.fn()
}));

vi.mock('$app/state', () => ({
  page: {
    get url() {
      return mockState.pageUrl;
    },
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
    playbackStatus: 'playing',
    get currentTime() {
      return mockState.currentTime;
    },
    get duration() {
      return mockState.duration;
    },
    volume: 0.75,
    isPlaying: true,
    get hasNext() {
      return true;
    },
    get hasPrevious() {
      return true;
    },
    get trackStep() {
      return 0;
    },
    shuffle: false,
    shuffleAvailable: true,
    get repeat() {
      return mockState.repeat;
    },
    repeatAvailable: true,
    speedAdjustable: false,
    playbackRate: 1,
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
    showsSession: false,
    hasOtherDevices: false,
    place: 'iPhone'
  }
}));

const mockSongsById = new Map<number, { id: number; likedAtUtc?: string | null }>();

vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    songs: [],
    builtSongs: [],
    albums: [],
    leadArtistGroups: [],
    genreGroups: [],
    decadeGroups: [],
    grantors: [],
    grantorOf: () => null,
    isLoading: false,
    hasLoaded: true,
    loaded: true,
    error: null,
    loadSongs: vi.fn(),
    revalidate: vi.fn(),
    refreshAlbums: vi.fn(),
    ensureLoaded: vi.fn(),
    startLive: vi.fn(),
    stopLive: vi.fn(),
    findAlbumByKey: () => null,
    songsById: mockSongsById,
    likedAtOf: (song?: { likedAtUtc?: string | null }) =>
      song && 'likedAtUtc' in song
        ? (song.likedAtUtc ?? null)
        : mockState.isCurrentSongLiked
          ? '2026-01-01T00:00:00Z'
          : null,
    playStatsOf: () => ({ playCount: 0, lastPlayedAtUtc: null }),
    toggleLike: vi.fn(),
    ratingOf: () => null as number | null,
    setRating: vi.fn()
  }
}));

const { default: MiniPlayer } = await import('./MiniPlayer.svelte');
const { default: SongTransport } = await import('./file-browser/SongTransport.svelte');
const { default: InboxPreviewButton } = await import('./v2/inbox/InboxPreviewButton.svelte');
const { default: PipelineErrorsV2 } = await import('./v2/PipelineErrorsV2.svelte');
const { default: ScrobblingCard } = await import('./settings/ScrobblingCard.svelte');
const { default: LibraryAlbumsViewV2 } = await import('./v2/LibraryAlbumsViewV2.svelte');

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

function isSrOnly(element: AST.RegularElement): boolean {
  return element.attributes.some(
    (attr) =>
      attr.type === 'Attribute' &&
      attr.name === 'class' &&
      Array.isArray(attr.value) &&
      attr.value.some((v) => v.type === 'Text' && /\bsr-only\b/.test(v.data))
  );
}

function collectVisibleText(
  nodes: AST.Fragment['nodes'],
  parts: string[],
  skipSrOnly = false
): void {
  for (const node of nodes) {
    if (node.type === 'Text') {
      parts.push(node.data);
    } else if (
      node.type === 'RegularElement' &&
      !isAriaHidden(node) &&
      (!skipSrOnly || !isSrOnly(node))
    ) {
      collectVisibleText(node.fragment.nodes, parts, skipSrOnly);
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

/**
 * Computes accessible text by concatenating text nodes directly without inserting
 * synthetic spaces, so missing whitespace before `<span class="sr-only">` is caught.
 */
function exactAccessibleName(fragment: string): string {
  const ast = parse(fragment, { modern: true });
  const parts: string[] = [];
  collectVisibleText(ast.fragment.nodes, parts);
  return parts.join('').replace(/\s+/g, ' ').trim();
}

/** Computes only the visible label text (excluding `aria-hidden="true"` and `.sr-only`). */
function visibleLabelFromHtml(fragment: string): string {
  const ast = parse(fragment, { modern: true });
  const parts: string[] = [];
  collectVisibleText(ast.fragment.nodes, parts, true);
  return parts.join('').replace(/\s+/g, ' ').trim();
}

describe('MiniPlayer accessible names, phrasing markup, and slider focus rings', () => {
  beforeEach(() => {
    mockState.isMobile = false;
    mockState.deviceLine = null;
    mockState.isRemote = false;
    mockState.currentTime = 65;
    mockState.duration = 210;
    mockState.isPanelMounted = false;
    mockState.isMiniPlayerDismissed = false;
    mockState.isCurrentSongLiked = false;
    mockSongsById.clear();
    mockState.currentSong = midnightDrive;
    mockState.pageUrl = new URL('http://localhost/library?artist=The+Neon+Echoes');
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

    mockState.currentSong = midnightDrive;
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
      props: { node: sampleNode, onToggleExpected: () => {} }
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
      props: { node: leafNode, onToggleExpected: () => {} }
    });

    // The row itself, before its actions.
    const leafRow = leafBody.slice(0, leafBody.indexOf('md:hidden'));
    expect(leafRow).toContain('EmptyFolder');
    expect(leafRow).not.toContain('aria-expanded=');
    expect(leafRow).not.toMatch(/<button\b[^>]*>[\s\S]*?EmptyFolder[\s\S]*?<\/button>/);
    expect(leafBody).toMatch(
      /<div\b[^>]*class="[^"]*cursor-default[^"]*"[^>]*style="--depth:\s*0;?"[^>]*>[\s\S]*?EmptyFolder/
    );
    expect(leafBody).not.toMatch(/<div\b[^>]*focus-ring-inset[^>]*>[\s\S]*?EmptyFolder/);

    // Expandable via directFileCount > 0 renders a native button with aria-expanded="false".
    const { body: expandableFilesBody } = render(DirectoryTreeRow, {
      props: { node: sampleNode, onToggleExpected: () => {} }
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
      props: { node: parentNode, onToggleExpected: () => {} }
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
    mockState.currentSong = midnightDrive;
    mockSongsById.clear();
    mockSongsById.set(42, { id: 42 });

    mockState.isCurrentSongLiked = false;
    const unlikedBody = render(MiniPlayer).body;
    const unlikedFav = unlikedBody.match(/<button\b[^>]*aria-label="Favourite"[^>]*>/);
    expect(unlikedFav).not.toBeNull();
    expect(unlikedFav![0]).toContain('data-slot="button"');
    expect(unlikedFav![0]).toContain('aria-pressed="false"');

    mockState.isCurrentSongLiked = true;
    const likedBody = render(MiniPlayer).body;
    const likedFav = likedBody.match(/<button\b[^>]*aria-label="Favourite"[^>]*>/);
    expect(likedFav).not.toBeNull();
    expect(likedFav![0]).toContain('data-slot="button"');
    expect(likedFav![0]).toContain('aria-pressed="true"');
  });

  it.each([
    { mode: 'off' as RepeatMode, expectedLabel: 'Repeat off', expectActiveAttr: false },
    { mode: 'all' as RepeatMode, expectedLabel: 'Repeat all', expectActiveAttr: true },
    { mode: 'one' as RepeatMode, expectedLabel: 'Repeat one', expectActiveAttr: true }
  ])(
    'SongTransport repeat button omits aria-pressed and exposes "$expectedLabel" for mode "$mode"',
    ({ mode, expectedLabel, expectActiveAttr }) => {
      mockState.repeat = mode;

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
  });

  it('SleepTimerSubmenu uses DropdownMenu.CheckboxItem for End of track, liveAnnouncer, and focus handoff', () => {
    const source = readFileSync(
      new URL('file-browser/now-playing/SleepTimerSubmenu.svelte', import.meta.url),
      'utf8'
    );
    expect(source).toContain('<DropdownMenu.CheckboxItem');
    expect(source).toContain('checked={isEndOfTrack}');
    expect(source).toContain('onCheckedChange={handleEndOfTrackChange}');
    expect(source).toContain("channel: 'sleep-timer'");
    expect(source).toContain('captureFocusHandoff(subContentEl)');
    expect(source).not.toContain('<Check');
  });
});

describe('LibraryAlbumsViewV2 browse toolbar Tracks link accessible name', () => {
  beforeEach(() => {
    mockState.isMobile = false;
    mockState.pageUrl = new URL('http://localhost/library?year=2001');
  });

  it('keeps the Tracks link label in the accessibility tree below 640px without display:none', () => {
    const { body } = render(LibraryAlbumsViewV2);

    const anchors = [...body.matchAll(/<a\b([^>]*)>([\s\S]*?)<\/a>/g)];
    const tracksLink = anchors.find((match) => textFromHtml(match[2]) === 'Tracks');
    expect(tracksLink).toBeDefined();
    const [, attrs, inner] = tracksLink!;

    expect(attrs).toContain('title="Tracks"');
    expect(attrs).toContain('href="/tracks?year=2001"');
    expect(textFromHtml(inner)).toBe('Tracks');

    // The only text node must not be removed from the accessibility tree via Tailwind `hidden`
    // (display: none) unless the anchor also carries an explicit aria-label.
    const labelSpan = inner.match(/<span\b([^>]*)>\s*Tracks\s*<\/span>/);
    expect(labelSpan).not.toBeNull();
    const spanClassMatch = labelSpan![1].match(/class="([^"]*)"/);
    expect(spanClassMatch).not.toBeNull();
    const spanClasses = spanClassMatch![1].split(/\s+/);
    const hasAriaLabel = /\baria-label="[^"]+"/.test(attrs);
    if (!hasAriaLabel) {
      expect(spanClasses).not.toContain('hidden');
    }
    expect(spanClasses).toContain('max-sm:sr-only');
  });
});

describe('Button srContext, PipelineErrorsV2, and ScrobblingCard contextual names and headings', () => {
  const textSnippet = (label: string) =>
    createRawSnippet(() => ({
      render: () => `<span>${label}</span>`
    }));

  it('Button appends a spaced sr-only suffix in both <button> and <a> branches and omits it when empty', () => {
    const btnHtml = render(Button, {
      props: { srContext: 'for Midnight Drive', children: textSnippet('Retry') }
    }).body;
    const btnMatch = btnHtml.match(/<button\b[^>]*>([\s\S]*?)<\/button>/);
    expect(btnMatch).not.toBeNull();
    expect(btnMatch![1]).toContain('<span class="sr-only"> for Midnight Drive</span>');
    expect(visibleLabelFromHtml(btnMatch![1])).toBe('Retry');
    expect(exactAccessibleName(btnMatch![1])).toBe('Retry for Midnight Drive');

    const linkHtml = render(Button, {
      props: {
        href: '/track/42',
        srContext: 'for Midnight Drive',
        children: textSnippet('Open track')
      }
    }).body;
    const linkMatch = linkHtml.match(/<a\b[^>]*>([\s\S]*?)<\/a>/);
    expect(linkMatch).not.toBeNull();
    expect(linkMatch![1]).toContain('<span class="sr-only"> for Midnight Drive</span>');
    expect(visibleLabelFromHtml(linkMatch![1])).toBe('Open track');
    expect(exactAccessibleName(linkMatch![1])).toBe('Open track for Midnight Drive');

    const plainHtml = render(Button, {
      props: { children: textSnippet('Save') }
    }).body;
    expect(plainHtml).not.toContain('sr-only');

    const blankHtml = render(Button, {
      props: { srContext: '   ', children: textSnippet('Save') }
    }).body;
    expect(blankHtml).not.toContain('sr-only');
  });

  it('PipelineErrorsV2 exposes unique track-qualified accessible names starting with the visible label for all row actions', () => {
    const failedItems: FailedEnrichmentItem[] = [
      {
        id: 101,
        title: 'Midnight Drive',
        artist: 'The Neon Echoes',
        album: 'Night Tapes',
        fileName: '01-midnight-drive.flac',
        hasCoverArt: false,
        enrichmentError: 'No match found',
        lastAttemptedAtUtc: '2026-12-20T00:00:00Z'
      },
      {
        id: 102,
        title: 'Solstice in Oslo',
        artist: 'Kiasmos',
        album: 'II',
        fileName: '02-solstice.flac',
        hasCoverArt: false,
        enrichmentError: 'Timeout',
        lastAttemptedAtUtc: '2026-12-20T00:00:00Z'
      }
    ];
    const quarantinedItems: QuarantinedBuildItem[] = [
      {
        id: 201,
        title: 'Tape Loop No. 9',
        artist: 'Ryuichi Sakamoto',
        album: '12',
        fileName: '09-tape-loop.flac',
        hasCoverArt: false,
        libraryBuildError: 'Tag write failed',
        libraryBuildAttempts: 2,
        lastAttemptedAtUtc: '2026-12-20T00:00:00Z'
      },
      {
        id: 202,
        title: 'Sub-Zero Resonance',
        artist: 'Alva Noto',
        album: 'Xerrox',
        fileName: '03-sub-zero.flac',
        hasCoverArt: false,
        libraryBuildError: 'Checksum mismatch',
        libraryBuildAttempts: 1,
        lastAttemptedAtUtc: '2026-12-20T00:00:00Z'
      }
    ];

    const { body } = render(PipelineErrorsV2, {
      props: {
        initialData: {
          failedEnrichment: failedItems,
          quarantined: quarantinedItems
        }
      }
    });

    const rowMatches = [...body.matchAll(/<li\b[^>]*>([\s\S]*?)<\/li>/g)];
    expect(rowMatches).toHaveLength(4);

    const rowButtons = rowMatches.flatMap(([, rowInner]) =>
      [...rowInner.matchAll(/<button\b[^>]*>([\s\S]*?)<\/button>/g)].map(([, inner]) => ({
        visible: visibleLabelFromHtml(inner),
        accessible: exactAccessibleName(inner)
      }))
    );

    expect(rowButtons).toEqual([
      { visible: 'Edit tags', accessible: 'Edit tags for Midnight Drive' },
      { visible: 'Retry', accessible: 'Retry for Midnight Drive' },
      { visible: 'Edit tags', accessible: 'Edit tags for Solstice in Oslo' },
      { visible: 'Retry', accessible: 'Retry for Solstice in Oslo' },
      { visible: 'Edit tags', accessible: 'Edit tags for Tape Loop No. 9' },
      { visible: 'Rebuild', accessible: 'Rebuild for Tape Loop No. 9' },
      { visible: 'Edit tags', accessible: 'Edit tags for Sub-Zero Resonance' },
      { visible: 'Rebuild', accessible: 'Rebuild for Sub-Zero Resonance' }
    ]);

    for (const btn of rowButtons) {
      expect(btn.accessible.startsWith(btn.visible)).toBe(true);
    }
    expect(new Set(rowButtons.map((b) => b.accessible)).size).toBe(rowButtons.length);
  });

  function renderScrobbling(
    overrides: Partial<ScrobblingStatusResponse> = {},
    options: { admin?: boolean; initialLbEditing?: boolean } = {}
  ): string {
    const settingsState = new SettingsState();
    settingsState.account.scrobblingLoaded = true;
    settingsState.account.scrobblingStatus = {
      lastFmAppConfigured: true,
      lastFmConnected: true,
      lastFmUsername: 'alex_fm',
      listenBrainzConnected: true,
      listenBrainzBaseUrl: 'https://api.listenbrainz.org',
      listenBrainzUsername: 'alex_lb',
      sendNowPlaying: true,
      queue: {
        pendingCount: 0,
        failedCount: 0,
        lastScrobbledAtUtc: null,
        lastError: null
      },
      ...overrides
    };
    return render(ScrobblingCard, {
      props: {
        admin: options.admin ?? true,
        settingsState,
        initialLbEditing: options.initialLbEditing ?? false
      }
    }).body;
  }

  it('ScrobblingCard renders h2 -> h3 heading hierarchy and role="group" service containers linked via aria-labelledby', () => {
    const html = renderScrobbling();

    const scrobblingHeading = html.match(/<h2\b[^>]*>([\s\S]*?)<\/h2>/);
    expect(scrobblingHeading).not.toBeNull();
    expect(exactAccessibleName(scrobblingHeading![1])).toBe('Scrobbling');

    const lastFmHeading = html.match(/<h3\b[^>]*\bid="([^"]+)"[^>]*>([\s\S]*?)<\/h3>/g);
    expect(lastFmHeading).toHaveLength(2);

    const lastFmMatch = html.match(/<h3\b[^>]*\bid="([^"]+)"[^>]*>\s*Last\.fm\s*<\/h3>/);
    const lbMatch = html.match(/<h3\b[^>]*\bid="([^"]+)"[^>]*>\s*ListenBrainz\s*<\/h3>/);
    expect(lastFmMatch).not.toBeNull();
    expect(lbMatch).not.toBeNull();
    expect(lastFmMatch![1]).not.toBe(lbMatch![1]);

    expect(html).toMatch(
      new RegExp(`<div\\b[^>]*role="group"[^>]*aria-labelledby="${lastFmMatch![1]}"[^>]*>`)
    );
    expect(html).toMatch(
      new RegExp(`<div\\b[^>]*role="group"[^>]*aria-labelledby="${lbMatch![1]}"[^>]*>`)
    );
  });

  it('ScrobblingCard exposes service-qualified accessible names starting with visible labels for Test, Disconnect, Connect, Edit, Cancel, and Save', () => {
    const extractButtons = (html: string) =>
      [...html.matchAll(/<button\b([^>]*)>([\s\S]*?)<\/button>/g)]
        .filter((match) => !match[1].includes('aria-label='))
        .map((match) => ({
          visible: visibleLabelFromHtml(match[2]),
          accessible: exactAccessibleName(match[2])
        }));

    // Connected state: Last.fm (Test, Disconnect) + ListenBrainz (Test, Edit, Disconnect)
    const connectedButtons = extractButtons(renderScrobbling());
    expect(connectedButtons).toEqual([
      { visible: 'Test', accessible: 'Test for Last.fm' },
      { visible: 'Disconnect', accessible: 'Disconnect for Last.fm' },
      { visible: 'Test', accessible: 'Test for ListenBrainz' },
      { visible: 'Edit', accessible: 'Edit for ListenBrainz' },
      { visible: 'Disconnect', accessible: 'Disconnect for ListenBrainz' }
    ]);
    for (const btn of connectedButtons) {
      expect(btn.accessible.startsWith(btn.visible)).toBe(true);
    }
    expect(new Set(connectedButtons.map((b) => b.accessible)).size).toBe(connectedButtons.length);

    // Disconnected state: Last.fm (Connect) + ListenBrainz (Test, Save)
    const disconnectedButtons = extractButtons(
      renderScrobbling({
        lastFmConnected: false,
        lastFmUsername: null,
        listenBrainzConnected: false,
        listenBrainzUsername: null
      })
    );
    expect(disconnectedButtons).toEqual([
      { visible: 'Connect', accessible: 'Connect for Last.fm' },
      { visible: 'Test', accessible: 'Test for ListenBrainz' },
      { visible: 'Save', accessible: 'Save for ListenBrainz' }
    ]);
    for (const btn of disconnectedButtons) {
      expect(btn.accessible.startsWith(btn.visible)).toBe(true);
    }

    // Connected + editing ListenBrainz: includes Cancel, Test, and Save for ListenBrainz
    const editingButtons = extractButtons(renderScrobbling({}, { initialLbEditing: true }));
    expect(editingButtons).toEqual([
      { visible: 'Test', accessible: 'Test for Last.fm' },
      { visible: 'Disconnect', accessible: 'Disconnect for Last.fm' },
      { visible: 'Disconnect', accessible: 'Disconnect for ListenBrainz' },
      { visible: 'Cancel', accessible: 'Cancel for ListenBrainz' },
      { visible: 'Test', accessible: 'Test for ListenBrainz' },
      { visible: 'Save', accessible: 'Save for ListenBrainz' }
    ]);
    for (const btn of editingButtons) {
      expect(btn.accessible.startsWith(btn.visible)).toBe(true);
    }
  });
});
