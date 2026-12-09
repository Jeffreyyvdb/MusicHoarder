import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { parse, type AST } from 'svelte/compiler';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { mediaFocusRingClass } from '#lib/utils.ts';
import type { DirectoryMatchNode } from '#lib/api-client.ts';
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
  isPlaying: true
};

vi.mock('$app/navigation', () => ({
  goto: vi.fn()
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
    get currentSong() {
      return mockState.currentSong;
    },
    get isPanelMounted() {
      return false;
    },
    get isMiniPlayerDismissed() {
      return false;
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
    togglePlay: vi.fn(),
    playNext: vi.fn(),
    playPrevious: vi.fn(),
    seek: vi.fn(),
    setVolume: vi.fn(),
    toggleMute: vi.fn(),
    dismissMiniPlayer: vi.fn()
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

vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    songsById: new Map(),
    toggleLike: vi.fn()
  }
}));

const { default: MiniPlayer } = await import('./MiniPlayer.svelte');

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

  it('desktop seek and volume sliders apply mediaFocusRingClass and volume reveals fill/thumb on focus-visible', () => {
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
    expect(volumeInner).toContain('group-focus-visible:opacity-100');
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
