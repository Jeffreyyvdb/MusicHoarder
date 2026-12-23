import { updated } from '$app/state';

/** Shared, so the shell's notice and a failed view's notice replace each other instead of stacking. */
export const APP_UPDATE_TOAST_ID = 'app-update';

const CHECK_TIMEOUT_MS = 3_000;

export function reloadApp() {
  location.reload();
}

/**
 * Whether the server now runs another build than this tab. A deploy deletes the old build's
 * chunks, so after a failed `import()` this tells a stale tab from a bad connection. Offline and
 * unanswered checks count as "no": reloading then would lose the page that is still on screen.
 */
export async function isNewBuildLive(): Promise<boolean> {
  if (!navigator.onLine) return false;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const timeout = new Promise<boolean>((resolve) => {
    timer = setTimeout(() => resolve(false), CHECK_TIMEOUT_MS);
  });
  try {
    return await Promise.race([updated.check(), timeout]);
  } finally {
    clearTimeout(timer);
  }
}
