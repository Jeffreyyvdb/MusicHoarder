import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from 'vitest';
import type { SkipEntry } from './skip-outbox.ts';

/**
 * The skip outbox against a fake `localStorage` and a fake server: a skip is stored before it is
 * sent, leaves only when the server has it (or refuses the account), and waits per account.
 */

const USER = 'user-a';
const KEY = `mh:skips:${USER}`;
const DAY_MS = 24 * 60 * 60 * 1000;

let stored: Map<string, string>;
let storageBroken: boolean;
let doc: { visibilityState: string; listeners: (() => void)[] };
let fetchMock: Mock<(...args: unknown[]) => Promise<unknown>>;
let stop: () => void;

const ok = () => ({ ok: true, status: 200, json: async () => ({ recorded: 1 }) });
const failure = (status: number, error?: string) => ({
  ok: false,
  status,
  json: async () => (error ? { error } : {})
});

const entry = (id: string, ageMs = 0): SkipEntry => ({
  id,
  songId: 7,
  skippedAtUtc: new Date(Date.now() - ageMs).toISOString(),
  positionSeconds: 3,
  source: 'app'
});

const waiting = (key = KEY): SkipEntry[] => JSON.parse(stored.get(key) ?? '[]') as SkipEntry[];
const sentIn = (call: number): SkipEntry[] =>
  (
    JSON.parse((fetchMock.mock.calls[call][1] as { body: string }).body) as {
      skips: SkipEntry[];
    }
  ).skips;

async function load(userId: string | null = USER) {
  const outbox = await import('./skip-outbox.ts');
  if (userId !== null) stop = outbox.startSkipOutbox(userId);
  await outbox.flushSkips();
  return outbox;
}

beforeEach(() => {
  vi.resetModules();
  stored = new Map();
  storageBroken = false;
  stop = () => {};
  doc = { visibilityState: 'visible', listeners: [] };
  fetchMock = vi.fn<(...args: unknown[]) => Promise<unknown>>(async () => ok());
  const guarded = <T>(action: () => T): T => {
    if (storageBroken) throw new DOMException('denied', 'SecurityError');
    return action();
  };
  vi.stubGlobal('localStorage', {
    getItem: (key: string) => guarded(() => stored.get(key) ?? null),
    setItem: (key: string, value: string) => guarded(() => void stored.set(key, value)),
    removeItem: (key: string) => guarded(() => void stored.delete(key))
  });
  vi.stubGlobal('document', {
    get visibilityState() {
      return doc.visibilityState;
    },
    addEventListener: (_: string, listener: () => void) => doc.listeners.push(listener),
    removeEventListener: (_: string, listener: () => void) => {
      doc.listeners = doc.listeners.filter((other) => other !== listener);
    }
  });
  vi.stubGlobal('fetch', fetchMock);
});

afterEach(() => {
  stop();
  vi.unstubAllGlobals();
});

describe('recording a skip', () => {
  it('sends it with an id and the time, and forgets it once the server has it', async () => {
    const outbox = await load();

    outbox.recordSkip({ songId: 12, positionSeconds: 4.5, source: 'system' });
    await outbox.flushSkips();

    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toBe('/api/mh/api/listening/skips');
    expect(init).toMatchObject({ method: 'POST', keepalive: true });
    const [sent] = sentIn(0);
    expect(sent).toMatchObject({ songId: 12, positionSeconds: 4.5, source: 'system' });
    expect(sent.id).toMatch(
      /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/
    );
    expect(Math.abs(Date.parse(sent.skippedAtUtc) - Date.now())).toBeLessThan(5000);
    expect(waiting()).toEqual([]);
  });

  it('does nothing until an account is named, and nothing after it has left', async () => {
    const outbox = await load(null);
    outbox.recordSkip({ songId: 1, positionSeconds: 1, source: 'app' });
    await outbox.flushSkips();

    stop = outbox.startSkipOutbox(USER);
    stop();
    outbox.recordSkip({ songId: 1, positionSeconds: 1, source: 'app' });
    await outbox.flushSkips();

    expect(fetchMock).not.toHaveBeenCalled();
    expect(stored.size).toBe(0);
  });

  it('records a position nobody could have heard as unknown', async () => {
    const outbox = await load();

    outbox.recordSkip({ songId: 1, positionSeconds: Number.NaN, source: 'app' });
    outbox.recordSkip({ songId: 2, positionSeconds: -1, source: 'app' });
    await outbox.flushSkips();

    const sent = fetchMock.mock.calls.flatMap((_, call) => sentIn(call));
    expect(sent.map((skip) => skip.positionSeconds)).toEqual([null, null]);
  });

  it('counts only songs of the signed-in account’s library', async () => {
    const outbox = await load();
    expect(outbox.tracksSkips({ id: 5, streamUrl: '/api/mh/songs/5/stream' })).toBe(true);
    expect(outbox.tracksSkips({ id: 5, streamUrl: '/api/mh/api/share/t/songs/5/stream' })).toBe(
      false
    );
    stop();
    expect(outbox.tracksSkips({ id: 5, streamUrl: '/api/mh/songs/5/stream' })).toBe(false);
  });
});

describe('a skip the server did not take', () => {
  it.each([
    ['the network is down', () => Promise.reject(new TypeError('Load failed'))],
    ['the server fails', () => Promise.resolve(failure(503))],
    ['the session lapsed', () => Promise.resolve(failure(401))]
  ])('waits, under the same id, when %s', async (_, answer) => {
    const outbox = await load();
    fetchMock.mockImplementationOnce(answer);

    outbox.recordSkip({ songId: 12, positionSeconds: 4.5, source: 'app' });
    await outbox.flushSkips();
    const [kept] = waiting();
    expect(kept).toMatchObject({ songId: 12 });

    await outbox.flushSkips();
    expect(sentIn(1)).toEqual([kept]);
    expect(waiting()).toEqual([]);
  });

  it.each([
    ['may not record skips (the demo account)', failure(403, 'demo_read_only')],
    ['is refused the batch', failure(400)]
  ])('is dropped when the account %s', async (_, answer) => {
    const outbox = await load();
    fetchMock.mockResolvedValueOnce(answer);

    outbox.recordSkip({ songId: 12, positionSeconds: 4.5, source: 'app' });
    await outbox.flushSkips();

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(waiting()).toEqual([]);
  });

  it('is tried again when the page is hidden', async () => {
    const outbox = await load();
    fetchMock.mockRejectedValueOnce(new TypeError('Load failed'));
    outbox.recordSkip({ songId: 12, positionSeconds: 4.5, source: 'app' });
    await outbox.flushSkips();
    expect(waiting()).toHaveLength(1);

    doc.visibilityState = 'hidden';
    for (const listener of doc.listeners) listener();
    await outbox.flushSkips();

    expect(fetchMock).toHaveBeenCalledTimes(2);
    expect(waiting()).toEqual([]);
  });

  it('is sent when its account is next here', async () => {
    stored.set(KEY, JSON.stringify([entry('left-behind')]));

    await load();

    expect(sentIn(0).map((skip) => skip.id)).toEqual(['left-behind']);
    expect(waiting()).toEqual([]);
  });

  it('stays put while another account is signed in', async () => {
    stored.set(KEY, JSON.stringify([entry('left-behind')]));

    const outbox = await load('user-b');
    outbox.recordSkip({ songId: 1, positionSeconds: 1, source: 'app' });
    await outbox.flushSkips();

    expect(sentIn(0).map((skip) => skip.id)).not.toContain('left-behind');
    expect(waiting().map((skip) => skip.id)).toEqual(['left-behind']);
  });
});

describe('what the outbox holds', () => {
  beforeEach(() => {
    fetchMock.mockRejectedValue(new TypeError('Load failed'));
  });

  it('is at most 500 skips, the newest', async () => {
    const outbox = await load();

    await outbox.appendSkips(Array.from({ length: 501 }, (_, i) => entry(`skip-${i}`)));

    const ids = waiting().map((skip) => skip.id);
    expect(ids).toHaveLength(500);
    expect(ids[0]).toBe('skip-1');
    expect(ids.at(-1)).toBe('skip-500');
  });

  it('lets go of a skip older than 90 days without sending it', async () => {
    stored.set(KEY, JSON.stringify([entry('old', 91 * DAY_MS), entry('recent', 89 * DAY_MS)]));
    fetchMock.mockResolvedValue(ok());

    await load();

    expect(sentIn(0).map((skip) => skip.id)).toEqual(['recent']);
    expect(waiting()).toEqual([]);
  });

  it('goes out 200 at a time', async () => {
    stored.set(KEY, JSON.stringify(Array.from({ length: 450 }, (_, i) => entry(`skip-${i}`))));
    fetchMock.mockResolvedValue(ok());

    await load();

    expect(fetchMock.mock.calls.map((_, call) => sentIn(call).length)).toEqual([200, 200, 50]);
    expect(waiting()).toEqual([]);
  });

  it('takes an entry it already holds once', async () => {
    const outbox = await load();

    expect(await outbox.appendSkips([entry('same')])).toBe(true);
    expect(await outbox.appendSkips([entry('same')])).toBe(true);

    expect(waiting().map((skip) => skip.id)).toEqual(['same']);
  });

  it('keeps a skip pressed while a request was out', async () => {
    const outbox = await load();
    let answer: (response: unknown) => void = () => {};
    fetchMock.mockImplementationOnce(() => new Promise((resolve) => (answer = resolve)));
    fetchMock.mockResolvedValue(ok());

    await outbox.appendSkips([entry('first')]);
    await outbox.appendSkips([entry('second')]);
    answer(ok());
    await outbox.flushSkips();
    await outbox.flushSkips();

    expect(sentIn(1).map((skip) => skip.id)).toEqual(['second']);
    expect(waiting()).toEqual([]);
  });

  it('ignores stored text that is not a list of skips', async () => {
    stored.set(KEY, '{"not":"a list"');
    fetchMock.mockResolvedValue(ok());

    const outbox = await load();
    await outbox.appendSkips([entry('fresh')]);
    await outbox.flushSkips();

    expect(fetchMock.mock.calls.flatMap((_, call) => sentIn(call)).map((s) => s.id)).toEqual([
      'fresh'
    ]);
  });
});

describe('without storage', () => {
  it('sends the skip straight away, and says whether the server took it', async () => {
    const outbox = await load();
    storageBroken = true;

    expect(await outbox.appendSkips([entry('direct')])).toBe(true);
    expect(sentIn(0).map((skip) => skip.id)).toEqual(['direct']);

    fetchMock.mockRejectedValueOnce(new TypeError('Load failed'));
    expect(await outbox.appendSkips([entry('lost')])).toBe(false);
  });
});
