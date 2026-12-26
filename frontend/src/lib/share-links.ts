import { toast } from 'svelte-sonner';
import {
  createPlaylistShare,
  createSongShare,
  listSongShares,
  shareUrl,
  type ShareExpirationOptions,
  type SongShareView
} from '#lib/api-client.ts';
import { shareSkin } from '#lib/hardware/hardware-mode.svelte.ts';

/**
 * Public share links for every "Share link…" item: a song row's menu (TrackRowMenu), the album
 * page's ⋯ and Now Playing's ⋯ — one label in all three, since the action makes a link.
 *
 * Two constraints pull against each other. `navigator.share` needs a live user activation, and iOS
 * spends it across a network round trip — so a link minted inside the tap can no longer open the
 * share sheet. The first answer was to mint when the menu OPENED; but a link is a public,
 * unauthenticated stream of the song, and that minted one every time an admin opened a menu to go
 * to an album or read the song info, with nothing in the app that lists or revokes them.
 *
 * So opening a menu is read-only now: it looks up a link that already exists (`findShareLink`), and
 * a link is only ever minted when Share link… is picked (`shareLink`). When the pick has to mint, the
 * tap's activation goes to the clipboard instead — a ClipboardItem whose content is the pending
 * mint is accepted inside the gesture by WebKit and Chromium alike — and the share sheet is one
 * more (activated) tap away, on the toast.
 */

export type ShareScope = 'song' | 'album' | 'playlist';
export type ShareLink = {
  url: string;
  title: string;
  songId?: number;
  playlistId?: number;
  skin?: string | null;
  expiresAtUtc?: string | null;
};

function normalizedSkin(skin: string | null | undefined): 'hardware' | 'default' {
  return skin === 'hardware' ? 'hardware' : 'default';
}

function toLink(share: SongShareView): ShareLink {
  const link: ShareLink = {
    url: shareUrl(share.token),
    title: share.artist ? `${share.title} — ${share.artist}` : share.title,
    skin: share.skin ?? null
  };
  if (share.songId != null) link.songId = share.songId;
  if (share.playlistId != null) link.playlistId = share.playlistId;
  if (share.expiresAtUtc != null) link.expiresAtUtc = share.expiresAtUtc;
  return link;
}

function isExpiredShare(share: Pick<SongShareView, 'expiresAtUtc'>): boolean {
  if (!share.expiresAtUtc) return false;
  const parsed = Date.parse(share.expiresAtUtc);
  return Number.isFinite(parsed) && parsed <= Date.now();
}

/**
 * The active link for `scope` among `targetIds`, preferring earlier ids. An album link is looked
 * for across the whole album because the server keys it on whichever track it was created from; a
 * playlist link is keyed by `playlistId`.
 */
export function pickExistingShare(
  shares: readonly SongShareView[],
  targetIds: readonly number[],
  scope: ShareScope
): SongShareView | null {
  const matching = shares.filter(
    (s) => String(s.scope).toLowerCase() === scope && !isExpiredShare(s)
  );
  for (const id of targetIds) {
    const hit =
      scope === 'playlist'
        ? matching.find((s) => s.playlistId === id)
        : matching.find((s) => s.songId === id);
    if (hit) return hit;
  }
  return null;
}

// The active links, fetched at most once per short window: opening a menu on ten rows in a row costs
// one request, not ten. Dropped after a mint so the new link is found next time.
const LIST_TTL_MS = 30_000;
let listed: { at: number; promise: Promise<SongShareView[]> } | null = null;

function activeShares(): Promise<SongShareView[]> {
  const now = Date.now();
  if (!listed || now - listed.at > LIST_TTL_MS) {
    // eslint-disable-next-line local/no-silent-fetch-catch -- best-effort read-only cache of existing share links
    listed = { at: now, promise: listSongShares().catch(() => []) };
  }
  return listed.promise;
}

/** Forget the cached list, for example after a link is revoked. */
export function resetShareLinkCache(): void {
  listed = null;
}

/** Read-only: the link that already exists for this song or album, or null. Never creates one. */
export async function findShareLink(
  songIds: readonly number[],
  scope: ShareScope
): Promise<ShareLink | null> {
  if (songIds.length === 0) return null;
  const hit = pickExistingShare(await activeShares(), songIds, scope);
  return hit ? toLink(hit) : null;
}

/**
 * Persists an expiration change on an existing active share link via `POST /api/shares` and updates
 * the in-memory share link cache so subsequent lookups see the saved expiration immediately.
 */
export async function updateShareLinkExpiration(opts: {
  known: ShareLink;
  songId?: number;
  playlistId?: number;
  scope: ShareScope;
  expiresAtUtc?: string | null;
  clearExpiration?: boolean;
}): Promise<ShareLink> {
  const expiration: ShareExpirationOptions = opts.clearExpiration
    ? { clearExpiration: true }
    : { expiresAtUtc: opts.expiresAtUtc ?? null };
  const share =
    opts.scope === 'playlist'
      ? await createPlaylistShare(opts.known.playlistId ?? opts.playlistId!, undefined, expiration)
      : await createSongShare(opts.known.songId ?? opts.songId!, opts.scope, undefined, expiration);
  if (listed) {
    const prev = listed.promise;
    listed = {
      at: Date.now(),
      promise: prev.then((items) => {
        const idx = items.findIndex((s) => s.id === share.id || s.token === share.token);
        if (idx === -1) return [...items, share];
        const next = items.slice();
        next[idx] = share;
        return next;
      })
    };
  }
  return toLink(share);
}

async function mint(
  target: { songId?: number; playlistId?: number; scope: ShareScope },
  skin: 'hardware' | 'default',
  expiration?: ShareExpirationOptions
): Promise<ShareLink> {
  const share = await (target.scope === 'playlist'
    ? createPlaylistShare(target.playlistId!, skin, expiration)
    : createSongShare(target.songId!, target.scope, skin, expiration));
  listed = null;
  return toLink(share);
}

function canOpenShareSheet(url: string): boolean {
  return (
    typeof navigator !== 'undefined' &&
    typeof navigator.share === 'function' &&
    navigator.canShare?.({ url }) !== false
  );
}

/**
 * Starts a clipboard write whose text is the pending link. It must be called synchronously inside
 * the tap: the write claims the activation now and fills in the text when the mint lands. Resolves
 * false where the browser has no promise-valued ClipboardItem, or refuses the write.
 */
function copyWhenReady(pending: Promise<ShareLink>): Promise<boolean> {
  try {
    if (typeof ClipboardItem === 'undefined' || !navigator.clipboard?.write) {
      return Promise.resolve(false);
    }
    const text = pending.then((link) => new Blob([link.url], { type: 'text/plain' }));
    // A failed mint is reported by the caller; don't let it also surface as an unhandled rejection.
    text.catch(() => {});
    const item = new ClipboardItem({ 'text/plain': text });
    return navigator.clipboard.write([item]).then(
      () => true,
      () => false
    );
  } catch {
    return Promise.resolve(false);
  }
}

function describeFor(noun: ShareScope): string {
  return `Anyone with the link can play this ${noun} and see its lyrics.`;
}

/** The share sheet, falling back to the clipboard, falling back to showing the link. */
async function handOff(link: ShareLink, noun: ShareScope): Promise<void> {
  if (canOpenShareSheet(link.url)) {
    try {
      await navigator.share({ url: link.url, title: link.title });
      return; // the sheet is its own confirmation
    } catch (err) {
      // Closing the sheet without picking anything is not a failure worth a toast.
      if (err instanceof DOMException && err.name === 'AbortError') return;
      // Anything else (no activation left, a permissions policy) falls through to the clipboard.
    }
  }
  try {
    await navigator.clipboard.writeText(link.url);
    toast.success('Share link copied', { description: describeFor(noun) });
  } catch {
    toast.info('Share link created', { description: link.url, duration: 12000 });
  }
}

// How long the "Creating share link…" toast may stay up. A loading toast auto-closes like any other
// but has no close button, so it is held past any round trip the proxy allows (it gives up after
// 10s) without being able to leave a spinner up for good if the request never settles.
const PENDING_TOAST_MS = 30_000;

/**
 * The Share link… item. `known` is what `findShareLink` found when the menu opened: with it, the share
 * sheet opens straight from the tap. Without it the link is minted now and copied as it lands: a
 * "Creating share link…" toast shows at once (the menu has already closed, so the round trip would
 * otherwise pass in silence) and turns into the outcome, whose toast carries a Share button for the
 * sheet.
 */
export function shareLink(opts: {
  known: ShareLink | null;
  songId?: number;
  playlistId?: number;
  scope: ShareScope;
  expiresAtUtc?: string | null;
  clearExpiration?: boolean;
}): void {
  const noun = opts.scope;
  const skin = shareSkin();
  const expiration: ShareExpirationOptions | undefined =
    opts.expiresAtUtc !== undefined || opts.clearExpiration
      ? { expiresAtUtc: opts.expiresAtUtc, clearExpiration: opts.clearExpiration }
      : undefined;
  if (opts.known) {
    // Keep the share sheet synchronous inside the user's tap; if the sharer toggled SPEC-01 or
    // changed expiration since this link was last created, sync on the server in the background.
    const skinChanged = normalizedSkin(opts.known.skin) !== skin;
    const expirationChanged = expiration !== undefined;
    if (skinChanged || expirationChanged) {
      const known = opts.known;
      if (skinChanged) known.skin = skin === 'hardware' ? 'hardware' : null;
      if (expiration?.clearExpiration) known.expiresAtUtc = null;
      else if (expiration?.expiresAtUtc !== undefined) known.expiresAtUtc = expiration.expiresAtUtc;
      listed = null;
      // The link is out already, so a refused expiry must not pass for one that was set. A missed
      // skin only changes how the page looks.
      const syncFailed = () => {
        if (expirationChanged) {
          toast.error('The link still works, but its expiration could not be changed', {
            description: 'Open Share again to retry.'
          });
        }
      };
      if (opts.scope === 'playlist') {
        const targetPlaylistId = known.playlistId ?? opts.playlistId!;
        void createPlaylistShare(targetPlaylistId, skin, expiration).catch(syncFailed);
      } else {
        const targetSongId = known.songId ?? opts.songId!;
        void createSongShare(targetSongId, opts.scope, skin, expiration).catch(syncFailed);
      }
    }
    void handOff(opts.known, noun);
    return;
  }

  const pending = mint(
    { songId: opts.songId, playlistId: opts.playlistId, scope: opts.scope },
    skin,
    expiration
  );
  const copied = copyWhenReady(pending);
  // Every outcome below reuses this id, so the pending toast changes in place rather than stacking
  // a second one. An update merges over the pending toast's props: `duration: undefined` hands the
  // settled toast back to the Toaster's default lifetime.
  const id = toast.loading('Creating share link…', { duration: PENDING_TOAST_MS });
  void pending.then(
    async (link) => {
      const sheet = canOpenShareSheet(link.url)
        ? {
            label: 'Share…',
            onClick: () =>
              void navigator.share({ url: link.url, title: link.title }).catch(() => {})
          }
        : undefined;
      if (await copied) {
        toast.success('Share link copied', {
          id,
          duration: undefined,
          description: describeFor(noun),
          action: sheet
        });
        return;
      }
      // Nothing reached the clipboard (an older browser, or the write was refused): show the link,
      // with the share sheet — or a copy — one tap away.
      toast.info('Share link created', {
        id,
        description: link.url,
        duration: 12000,
        action: sheet ?? {
          label: 'Copy',
          onClick: () =>
            void navigator.clipboard.writeText(link.url).then(
              () => toast.success('Share link copied'),
              () => {}
            )
        }
      });
    },
    (err: unknown) => {
      toast.error(err instanceof Error ? err.message : 'Could not create share link', {
        id,
        duration: undefined
      });
    }
  );
}
