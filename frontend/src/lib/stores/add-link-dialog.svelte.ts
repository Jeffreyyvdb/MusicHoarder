import type { AddWishlistSourceResult, DiscoverResolveResult } from '#lib/api-client.ts';

/**
 * Shared "Add from link" dialog store — owns the open/closed state, optional prefilled URL,
 * and optional playlist-subscription callback for the single `AddFromUrlDialog` mounted in the
 * `(app)` layout. Opened from the top bar, Discover, the Add hub, chat threads, and the command
 * palette so every trigger shares one sheet and one behavior.
 */

export type AddLinkDialogOptions = {
  /** A link to prefill and resolve immediately when the sheet opens. */
  initialUrl?: string | null;
  /** Called after subscribing to a playlist so callers (e.g. Discover) can sync local state. */
  onPlaylistSubscribed?: (playlist: DiscoverResolveResult, result: AddWishlistSourceResult) => void;
};

let isOpen = $state(false);
let initialUrl = $state<string | null>(null);
let onPlaylistSubscribed = $state<AddLinkDialogOptions['onPlaylistSubscribed']>(undefined);
let seq = $state(0);

function open(options?: AddLinkDialogOptions): void {
  initialUrl = options?.initialUrl ?? null;
  onPlaylistSubscribed = options?.onPlaylistSubscribed;
  seq += 1;
  isOpen = true;
}

function close(): void {
  isOpen = false;
  initialUrl = null;
  onPlaylistSubscribed = undefined;
}

export const addLinkDialog = {
  get isOpen(): boolean {
    return isOpen;
  },
  set isOpen(value: boolean) {
    if (!value) {
      close();
    } else {
      isOpen = true;
    }
  },
  get initialUrl(): string | null {
    return initialUrl;
  },
  get onPlaylistSubscribed(): AddLinkDialogOptions['onPlaylistSubscribed'] {
    return onPlaylistSubscribed;
  },
  get seq(): number {
    return seq;
  },
  open,
  close
};
