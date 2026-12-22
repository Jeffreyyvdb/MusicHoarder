import { describe, expect, test } from 'bun:test';
import { shouldRefreshFromDelta } from '../www/offline.js';

describe('offline.js delta filtering (shouldRefreshFromDelta)', () => {
  test('skips refresh for non-ready song transitions and summary-only deltas', () => {
    const ready = new Set([1, 2]);

    // Waiting -> failed for a non-ready song does not affect playable offline list.
    expect(
      shouldRefreshFromDelta(
        {
          version: 5,
          baseVersion: 4,
          fullSync: false,
          bytes: 1000,
          waitsForWifi: false,
          songs: [{ id: 3, state: 'failed', failure: 'network', bytes: 0 }],
          removedSongIds: []
        },
        ready
      )
    ).toBe(false);

    // Waiting song removed does not affect playable offline list.
    expect(
      shouldRefreshFromDelta(
        {
          version: 6,
          baseVersion: 5,
          fullSync: false,
          bytes: 1000,
          waitsForWifi: true,
          songs: [],
          removedSongIds: [99]
        },
        ready
      )
    ).toBe(false);

    // Summary-only waitsForWifi toggle skips refresh.
    expect(
      shouldRefreshFromDelta(
        {
          version: 7,
          baseVersion: 6,
          fullSync: false,
          bytes: 1000,
          waitsForWifi: false,
          songs: [],
          removedSongIds: []
        },
        ready
      )
    ).toBe(false);
  });

  test('refreshes when a song enters or leaves ready, a cover arrives, collections change, or legacy/fullSync arrives', () => {
    const ready = new Set([1, 2]);

    // Legacy empty payload from older iOS build.
    expect(shouldRefreshFromDelta({}, ready)).toBe(true);
    expect(shouldRefreshFromDelta(null, ready)).toBe(true);

    // fullSync flag.
    expect(
      shouldRefreshFromDelta(
        { version: 2, baseVersion: 1, fullSync: true, songs: [], removedSongIds: [] },
        ready
      )
    ).toBe(true);

    // Song enters ready.
    expect(
      shouldRefreshFromDelta(
        {
          version: 3,
          baseVersion: 2,
          fullSync: false,
          songs: [{ id: 3, state: 'ready', bytes: 5000 }],
          removedSongIds: []
        },
        ready
      )
    ).toBe(true);

    // Previously ready song leaves ready state.
    expect(
      shouldRefreshFromDelta(
        {
          version: 4,
          baseVersion: 3,
          fullSync: false,
          songs: [{ id: 1, state: 'waiting', bytes: 0 }],
          removedSongIds: []
        },
        ready
      )
    ).toBe(true);

    // Previously ready song is removed.
    expect(
      shouldRefreshFromDelta(
        {
          version: 5,
          baseVersion: 4,
          fullSync: false,
          songs: [],
          removedSongIds: [2]
        },
        ready
      )
    ).toBe(true);

    // Cover artwork arrived.
    expect(
      shouldRefreshFromDelta(
        {
          version: 6,
          baseVersion: 5,
          fullSync: false,
          songs: [],
          removedSongIds: [],
          coverArrived: true
        },
        ready
      )
    ).toBe(true);

    // Collections changed.
    expect(
      shouldRefreshFromDelta(
        {
          version: 7,
          baseVersion: 6,
          fullSync: false,
          songs: [],
          removedSongIds: [],
          collections: [{ id: 'album:1', title: 'A', subtitle: '', songIds: [1] }]
        },
        ready
      )
    ).toBe(true);
  });
});

describe('offline.js DOM stability on non-ready deltas', () => {
  test('does not call library() or replace #collections/#songs DOM children on non-ready deltas', async () => {
    class FakeElement {
      id: string;
      hidden = false;
      disabled = false;
      textContent = '';
      value = '';
      max = '';
      src = '';
      alt = '';
      loading = '';
      type = '';
      className = '';
      dataset: Record<string, string> = {};
      children: FakeElement[] = [];
      replaceChildrenCalls = 0;
      attrs = new Map<string, string>();
      listeners = new Map<string, (() => void)[]>();

      constructor(id = '') {
        this.id = id;
      }

      get firstElementChild(): FakeElement | null {
        return this.children[0] ?? null;
      }

      replaceChildren(...nodes: FakeElement[]) {
        this.replaceChildrenCalls += 1;
        this.children = nodes;
      }

      append(...nodes: FakeElement[]) {
        this.children.push(...nodes);
      }

      addEventListener(type: string, fn: () => void) {
        const list = this.listeners.get(type) ?? [];
        list.push(fn);
        this.listeners.set(type, list);
      }

      setAttribute(name: string, value: string) {
        this.attrs.set(name, value);
      }

      getAttribute(name: string) {
        return this.attrs.get(name) ?? null;
      }

      removeAttribute(name: string) {
        this.attrs.delete(name);
      }

      toggleAttribute(name: string, force?: boolean) {
        if (force) this.attrs.set(name, '');
        else this.attrs.delete(name);
      }

      focus() {}
    }

    const elements = new Map<string, FakeElement>();
    const ids = [
      'collections-page',
      'collection',
      'collections',
      'collection-title',
      'collection-meta',
      'songs',
      'back',
      'play-all',
      'shuffle-all',
      'previous',
      'toggle',
      'next',
      'player-error-dismiss',
      'player-error-retry',
      'scrubber',
      'time-elapsed',
      'time-duration',
      'connect',
      'player',
      'player-error',
      'player-error-text',
      'now-title',
      'now-artist',
      'now-cover',
      'icon-play',
      'icon-pause'
    ];
    for (const id of ids) elements.set(id, new FakeElement(id));
    elements.get('connect')!.hidden = true;

    const libraryCalls: Record<string, unknown>[] = [];
    const listener: { onChanged: ((data: unknown) => void) | null } = { onChanged: null };

    const libraryResponse = {
      songs: [
        {
          id: 1,
          url: 'https://music.example.com/songs/1/stream',
          title: 'Ready Track',
          artist: 'Artist',
          album: 'Album',
          state: 'ready',
          bytes: 5_000_000,
          duration: 200,
          artwork: 'https://music.example.com/art/1',
          cover: 'capacitor://localhost/_capacitor_file_/art/1.jpg'
        },
        {
          id: 2,
          url: 'https://music.example.com/songs/2/stream',
          title: 'Pending Track',
          artist: 'Artist',
          album: 'Album',
          state: 'waiting',
          bytes: 0
        }
      ],
      collections: [
        {
          id: 'album:1',
          title: 'Album',
          subtitle: 'Artist',
          songIds: [1, 2],
          cover: 'capacitor://localhost/_capacitor_file_/art/1.jpg'
        }
      ],
      bytes: 5_000_000,
      waitsForWifi: false,
      version: 1
    };

    const g = globalThis as unknown as Record<string, unknown>;
    const prevWindow = g.window;
    const prevDocument = g.document;
    const prevHTMLElement = g.HTMLElement;
    const prevHTMLInputElement = g.HTMLInputElement;
    const prevHTMLImageElement = g.HTMLImageElement;
    const prevHTMLButtonElement = g.HTMLButtonElement;

    g.HTMLElement = FakeElement;
    g.HTMLInputElement = FakeElement;
    g.HTMLImageElement = FakeElement;
    g.HTMLButtonElement = FakeElement;
    g.document = {
      getElementById: (id: string) => elements.get(id) ?? null,
      createElement: () => new FakeElement(),
      body: { classList: { toggle: () => {} } }
    };
    g.window = {
      scrollTo: () => {},
      Capacitor: {
        PluginHeaders: [{ name: 'Downloads' }, { name: 'NativeAudio' }],
        nativePromise: (plugin: string, method: string, options: Record<string, unknown>) => {
          if (plugin === 'Downloads' && method === 'library') {
            libraryCalls.push(options);
            return Promise.resolve(libraryResponse);
          }
          return Promise.resolve({});
        },
        addListener: (plugin: string, event: string, handler: (data: unknown) => void) => {
          if (plugin === 'Downloads' && event === 'changed') {
            listener.onChanged = handler;
          }
        }
      }
    };

    try {
      // Dynamic import with cache-busting query so module-level `cap` binds to our fake window.
      const mod = await import(`../www/offline.js?dom-test=${Date.now()}`);
      const shown = await mod.showDownloads();
      expect(shown).toBe(true);
      expect(libraryCalls).toEqual([{}]); // no compact: true passed by offline.js

      const collectionsEl = elements.get('collections')!;
      const songsEl = elements.get('songs')!;
      const initialCollectionReplaces = collectionsEl.replaceChildrenCalls;
      const initialSongReplaces = songsEl.replaceChildrenCalls;
      expect(initialCollectionReplaces).toBe(1);

      // Emit non-ready delta (song 2 transitions waiting -> failed): no library() call, no DOM rebuild.
      listener.onChanged?.({
        version: 2,
        baseVersion: 1,
        fullSync: false,
        bytes: 5_000_000,
        waitsForWifi: false,
        songs: [{ id: 2, state: 'failed', failure: 'network', bytes: 0 }],
        removedSongIds: []
      });
      await Bun.sleep(0);

      expect(libraryCalls).toHaveLength(1);
      expect(collectionsEl.replaceChildrenCalls).toBe(initialCollectionReplaces);
      expect(songsEl.replaceChildrenCalls).toBe(initialSongReplaces);

      // Emit ready delta (song 2 enters ready): triggers library() and DOM update.
      const pending = libraryResponse.songs[1];
      if (pending) pending.state = 'ready';
      listener.onChanged?.({
        version: 3,
        baseVersion: 2,
        fullSync: false,
        bytes: 10_000_000,
        waitsForWifi: false,
        songs: [{ id: 2, state: 'ready', bytes: 5_000_000 }],
        removedSongIds: []
      });
      await Bun.sleep(0);

      expect(libraryCalls).toHaveLength(2);
      expect(collectionsEl.replaceChildrenCalls).toBe(initialCollectionReplaces + 1);
    } finally {
      g.window = prevWindow;
      g.document = prevDocument;
      g.HTMLElement = prevHTMLElement;
      g.HTMLInputElement = prevHTMLInputElement;
      g.HTMLImageElement = prevHTMLImageElement;
      g.HTMLButtonElement = prevHTMLButtonElement;
    }
  });
});
