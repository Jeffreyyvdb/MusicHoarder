/**
 * The question before a sign-out that takes downloaded music off the phone. Signing out starts from
 * more than one place and ends with the page it started from gone, so the dialog sits in the app
 * layout (`SignOutPrompt.svelte`) and `sign-out.ts` waits here for the answer.
 */
let pending = $state.raw<{ songs: number; answer: (go: boolean) => void } | null>(null);

export const signOutPrompt = {
  get songs(): number | null {
    return pending?.songs ?? null;
  },
  ask(songs: number): Promise<boolean> {
    pending?.answer(false);
    return new Promise((resolve) => {
      pending = { songs, answer: resolve };
    });
  },
  answer(go: boolean): void {
    pending?.answer(go);
    pending = null;
  }
};
