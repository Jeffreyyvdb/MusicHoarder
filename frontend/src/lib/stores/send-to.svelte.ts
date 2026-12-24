/**
 * "Send to…": which song or album the people picker is sending, if any. One sheet for the whole app
 * (SendToSheet, mounted by the (app) layout), opened from a song's ⋯ menu, an album's ⋯ and Now
 * Playing's ⋯ — so the menus only name the thing, and none of them mounts a sheet inside itself.
 */

export type SendToItem = {
  songId: number;
  scope: 'song' | 'album';
  /** The song or album title, for the sheet's header card. */
  title: string;
  subtitle?: string | null;
  coverUrl?: string | null;
  /** Opened from inside Now Playing (z-60): the sheet lifts above it. */
  nested?: boolean;
  /** Optional focus return handler (used when handed off from ShareSheet). */
  onCloseAutoFocus?: (e: Event) => void;
};

let item = $state<SendToItem | null>(null);
let open = $state(false);

export const sendTo = {
  get item(): SendToItem | null {
    return item;
  },
  get open(): boolean {
    return open;
  },
  set open(value: boolean) {
    open = value;
  },
  show(next: SendToItem): void {
    item = next;
    open = true;
  }
};
