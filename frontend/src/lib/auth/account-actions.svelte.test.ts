import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const toastError = vi.fn();
const gotoMock = vi.fn<(...args: unknown[]) => Promise<void>>(async () => {});
const forgetPushMock = vi.fn<() => Promise<void>>(async () => {});
const clearWidgetsMock = vi.fn<() => Promise<void>>(async () => {});
const clearNativeSkipsMock = vi.fn<() => Promise<void>>(async () => {});
const songsResetMock = vi.fn();
const playbackStopMock = vi.fn();
const playerStopMock = vi.fn();
const chatStopMock = vi.fn();

vi.mock('svelte-sonner', () => ({
  toast: {
    error: (...args: unknown[]) => toastError(...args)
  }
}));

vi.mock('$app/navigation', () => ({
  goto: (...args: unknown[]) => gotoMock(...args)
}));

vi.mock('#lib/push/web-push.ts', () => ({
  forgetPushOnSignOut: () => forgetPushMock()
}));

vi.mock('#lib/native/widgets.ts', () => ({
  clearWidgets: () => clearWidgetsMock()
}));

vi.mock('#lib/native/skips.ts', () => ({
  clearNativeSkips: () => clearNativeSkipsMock()
}));

vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { reset: () => songsResetMock() }
}));

vi.mock('#lib/stores/playback-sync.svelte.ts', () => ({
  playbackSync: { stop: () => playbackStopMock() }
}));

vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: { stop: () => playerStopMock() }
}));

vi.mock('#lib/stores/chat.svelte.ts', () => ({
  chatStore: { stop: () => chatStopMock() }
}));

const downloadedSongs = new Map<number, unknown>();
const forgetDownloadsMock = vi.fn<() => Promise<void>>(async () => {});
vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    get library() {
      return { songs: downloadedSongs };
    },
    get downloadedCollectionIds(): ReadonlySet<string> {
      return new Set();
    },
    get downloadedSongIds(): ReadonlySet<number> {
      return new Set(downloadedSongs.keys());
    },
    get readyPickedSongIds(): readonly number[] {
      return [];
    },
    get hasReady(): boolean {
      return false;
    },
    get waitsForWifi(): boolean {
      return false;
    },
    forget: () => forgetDownloadsMock()
  }
}));

import { signOutPrompt } from '#lib/stores/sign-out-prompt.svelte.ts';
import { accountActions } from './account-actions.svelte.ts';
import { APP_HOME } from '#lib/app-home.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

describe('accountActions', () => {
  let assignMock: ReturnType<typeof vi.fn>;
  let reloadMock: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    accountActions.reset();
    liveAnnouncer.reset();
    toastError.mockReset();
    downloadedSongs.clear();
    forgetDownloadsMock.mockReset().mockResolvedValue(undefined);
    gotoMock.mockReset().mockResolvedValue(undefined);
    forgetPushMock.mockReset().mockResolvedValue(undefined);
    clearWidgetsMock.mockReset().mockResolvedValue(undefined);
    clearNativeSkipsMock.mockReset().mockResolvedValue(undefined);
    songsResetMock.mockReset();
    playbackStopMock.mockReset();
    playerStopMock.mockReset();
    chatStopMock.mockReset();

    assignMock = vi.fn();
    reloadMock = vi.fn();
    vi.stubGlobal('location', { assign: assignMock, reload: reloadMock });
  });

  afterEach(() => {
    accountActions.reset();
    liveAnnouncer.reset();
    vi.unstubAllGlobals();
  });

  it('enforces a single-flight lock across switch and sign-out calls', async () => {
    const pending = deferred<Response>();
    const fetchMock = vi.fn(() => pending.promise);
    vi.stubGlobal('fetch', fetchMock);

    const first = accountActions.switchAccountWithFeedback('user-1');
    expect(accountActions.switchingTo).toBe('user-1');
    expect(accountActions.signingOut).toBe(false);
    expect(accountActions.busy).toBe(true);

    // Concurrent switch and sign-out calls are ignored without issuing a second request.
    const secondSwitch = await accountActions.switchAccountWithFeedback('user-2');
    const concurrentSignOut = await accountActions.signOutWithFeedback(false);
    expect(secondSwitch).toBe(false);
    expect(concurrentSignOut).toBe(false);
    expect(fetchMock).toHaveBeenCalledTimes(1);

    pending.resolve(
      new Response(
        JSON.stringify({
          user: {
            userId: 'user-1',
            email: 'a@example.com',
            role: 'Member',
            displayName: 'Alex',
            isActive: true
          }
        }),
        { status: 200 }
      )
    );

    const ok = await first;
    expect(ok).toBe(true);
    expect(assignMock).toHaveBeenCalledWith(APP_HOME);
    // Keeps busy state engaged while the hard reload lands.
    expect(accountActions.switchingTo).toBe('user-1');
  });

  it('preserves 404 pruned-session reload without showing an error toast', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response(null, { status: 404 }))
    );

    const ok = await accountActions.switchAccountWithFeedback('user-expired');
    expect(ok).toBe(true);
    expect(reloadMock).toHaveBeenCalledTimes(1);
    expect(assignMock).not.toHaveBeenCalled();
    expect(toastError).not.toHaveBeenCalled();
    expect(liveAnnouncer.assertiveMessage).toBe('');
  });

  it('shows a Retry toast and assertive screen-reader alert when switching fails with HTTP 500', async () => {
    const fetchMock = vi
      .fn<() => Promise<Response>>()
      .mockResolvedValueOnce(new Response('', { status: 500 }))
      .mockResolvedValueOnce(
        new Response(
          JSON.stringify({
            user: {
              userId: 'user-2',
              email: 'b@example.com',
              role: 'Member',
              displayName: 'Blake',
              isActive: true
            }
          }),
          { status: 200 }
        )
      );
    vi.stubGlobal('fetch', fetchMock);

    const ok = await accountActions.switchAccountWithFeedback('user-2');
    expect(ok).toBe(false);
    expect(accountActions.switchingTo).toBeNull();
    expect(accountActions.busy).toBe(false);
    expect(assignMock).not.toHaveBeenCalled();

    expect(toastError).toHaveBeenCalledTimes(1);
    const [message, toastOptions] = toastError.mock.calls[0] as [
      string,
      { action?: { label: string; onClick: () => void } }
    ];
    expect(message).toBe('The server could not complete this request. Try again in a moment.');
    expect(toastOptions?.action?.label).toBe('Retry');
    expect(liveAnnouncer.assertiveMessage).toBe(message);

    // Clicking Retry re-invokes the account switch.
    toastOptions.action?.onClick();
    await vi.waitFor(() => expect(assignMock).toHaveBeenCalledWith(APP_HOME));
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it('keeps local state and cached accounts intact when sign-out fails with HTTP 403 demo_read_only', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response(JSON.stringify({ error: 'demo_read_only' }), { status: 403 }))
    );
    const onBeforeNavigate = vi.fn();

    const ok = await accountActions.signOutWithFeedback(true, { onBeforeNavigate });
    expect(ok).toBe(false);
    expect(accountActions.signingOut).toBe(false);
    expect(accountActions.signingOutAll).toBe(false);
    expect(accountActions.busy).toBe(false);

    // Local stores, accounts cache hook, and navigation must remain untouched.
    expect(songsResetMock).not.toHaveBeenCalled();
    expect(playbackStopMock).not.toHaveBeenCalled();
    expect(playerStopMock).not.toHaveBeenCalled();
    expect(chatStopMock).not.toHaveBeenCalled();
    expect(onBeforeNavigate).not.toHaveBeenCalled();
    expect(gotoMock).not.toHaveBeenCalled();
    expect(assignMock).not.toHaveBeenCalled();

    expect(toastError).toHaveBeenCalledTimes(1);
    const [message, toastOptions] = toastError.mock.calls[0] as [
      string,
      { action?: { label: string; onClick: () => void } }
    ];
    expect(message).toBe('This action is disabled — the demo account is read-only.');
    expect(toastOptions?.action?.label).toBe('Retry');
    expect(liveAnnouncer.assertiveMessage).toBe(message);
  });

  it('keeps local state intact and announces failure when sign-out rejects with a network error', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => {
        throw new Error('');
      })
    );
    const onBeforeNavigate = vi.fn();

    const ok = await accountActions.signOutWithFeedback(false, { onBeforeNavigate });
    expect(ok).toBe(false);
    expect(accountActions.busy).toBe(false);
    expect(onBeforeNavigate).not.toHaveBeenCalled();
    expect(gotoMock).not.toHaveBeenCalled();
    expect(songsResetMock).not.toHaveBeenCalled();

    expect(toastError).toHaveBeenCalledWith(
      'Could not sign out. Try again in a moment.',
      expect.objectContaining({
        action: expect.objectContaining({ label: 'Retry' })
      })
    );
    expect(liveAnnouncer.assertiveMessage).toBe('Could not sign out. Try again in a moment.');
  });

  it('clears cached accounts only after server confirms sign-out and before navigating to /login', async () => {
    const order: string[] = [];
    const pending = deferred<Response>();
    vi.stubGlobal(
      'fetch',
      vi.fn(() => {
        order.push('fetch');
        return pending.promise;
      })
    );
    gotoMock.mockImplementation(async () => {
      order.push('goto');
    });

    const onBeforeNavigate = vi.fn(() => {
      order.push('clear-cache');
    });

    const signOutPromise = accountActions.signOutWithFeedback(false, { onBeforeNavigate });
    await vi.waitFor(() => expect(order).toEqual(['fetch']));
    expect(accountActions.signingOut).toBe(true);
    expect(accountActions.signingOutAll).toBe(false);
    // Cache is NOT cleared while the request is still in flight.
    expect(onBeforeNavigate).not.toHaveBeenCalled();

    // Concurrent calls while signing out are blocked.
    expect(await accountActions.switchAccountWithFeedback('user-1')).toBe(false);
    expect(await accountActions.signOutWithFeedback(true)).toBe(false);

    pending.resolve(new Response(JSON.stringify({ fallback: null }), { status: 200 }));
    const ok = await signOutPromise;

    expect(ok).toBe(true);
    expect(order).toEqual(['fetch', 'clear-cache', 'goto']);
    expect(songsResetMock).toHaveBeenCalledTimes(1);
    expect(playbackStopMock).toHaveBeenCalledTimes(1);
    expect(playerStopMock).toHaveBeenCalledTimes(1);
    expect(chatStopMock).toHaveBeenCalledTimes(1);
    expect(gotoMock).toHaveBeenCalledWith('/login', { refreshAll: true });
    // Soft navigation to /login completed, so the store resets for subsequent logins in this tab.
    expect(accountActions.signingOut).toBe(false);
    expect(accountActions.busy).toBe(false);
  });

  it('asks before a sign-out takes downloaded music, and keeping it changes nothing', async () => {
    downloadedSongs.set(1, {}).set(2, {});
    const fetchMock = vi.fn<typeof fetch>(async () => Response.json({}));
    vi.stubGlobal('fetch', fetchMock);
    const onBeforeNavigate = vi.fn();

    const kept = accountActions.signOutWithFeedback(false, { onBeforeNavigate });
    await vi.waitFor(() => expect(signOutPrompt.songs).toBe(2));
    signOutPrompt.answer(false);
    await kept;
    expect(fetchMock).not.toHaveBeenCalled();
    expect(forgetDownloadsMock).not.toHaveBeenCalled();
    expect(onBeforeNavigate).not.toHaveBeenCalled();
    expect(accountActions.busy).toBe(false);

    const left = accountActions.signOutWithFeedback(false, { onBeforeNavigate });
    await vi.waitFor(() => expect(signOutPrompt.songs).toBe(2));
    signOutPrompt.answer(true);
    await left;
    expect(fetchMock).toHaveBeenCalled();
    expect(forgetDownloadsMock).toHaveBeenCalledOnce();
    expect(onBeforeNavigate).toHaveBeenCalledOnce();
  });

  it('reloads into APP_HOME when sign-out promotes a fallback parked account', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(
        async () =>
          new Response(
            JSON.stringify({
              fallback: {
                userId: 'user-parked',
                email: 'parked@example.com',
                role: 'Member',
                displayName: 'Parked',
                isActive: true
              }
            }),
            { status: 200 }
          )
      )
    );
    const onBeforeNavigate = vi.fn();

    const ok = await accountActions.signOutWithFeedback(false, { onBeforeNavigate });
    expect(ok).toBe(true);
    expect(assignMock).toHaveBeenCalledWith(APP_HOME);
    expect(gotoMock).not.toHaveBeenCalled();
    expect(onBeforeNavigate).not.toHaveBeenCalled();
    expect(accountActions.signingOut).toBe(true);
  });
});
