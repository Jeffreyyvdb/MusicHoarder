import { untrack } from 'svelte';

/**
 * Who owns the bottom slot on a phone: the tab bar (the default), a view's own toolbar (an Inbox
 * decision toolbar hides the tab bar the way `hidesBottomBarWhenPushed` does), or nothing.
 *
 * Claims stack: the last one wins, and releasing a claim restores whatever was there before it —
 * so two views that both claim (a detail replaced by the next detail while the first unmounts)
 * cannot leave the slot in the wrong state whatever order they mount and unmount in. AppShellV2
 * reads `kind` into `data-mh-bar`, which is what the content padding and the MiniPlayer's offset
 * derive from.
 *
 * Usage, in the component that owns the toolbar:
 *   $effect(() => bottomBar.claim('toolbar'));   // the returned release is the effect cleanup
 */

export type BottomBarKind = 'tabs' | 'toolbar' | 'none';

type Claim = {
  token: object;
  kind: Exclude<BottomBarKind, 'tabs'>;
  /** The toolbar's live height when it is not the tab bar's (a chat composer grows). */
  height?: () => number | undefined;
};

let claims = $state.raw<Claim[]>([]);

export const bottomBar = {
  get kind(): BottomBarKind {
    return claims.at(-1)?.kind ?? 'tabs';
  },
  /** The slot owner's height in px, when it reported one; the tab bar's otherwise. */
  get height(): number | undefined {
    return claims.at(-1)?.height?.();
  },
  /**
   * Take the slot. Returns the release; calling it more than once is harmless. `height`, read
   * reactively, reports a toolbar taller than the tab bar so what docks above it moves up.
   */
  claim(kind: Exclude<BottomBarKind, 'tabs'>, height?: () => number | undefined): () => void {
    const token = {};
    // Untracked: claim() is called from effects, and reading `claims` there would make the effect
    // depend on the very state it writes — re-running, releasing and re-claiming forever.
    untrack(() => {
      claims = [...claims, { token, kind, height }];
    });
    return () => {
      untrack(() => {
        if (claims.some((c) => c.token === token)) claims = claims.filter((c) => c.token !== token);
      });
    };
  }
};
