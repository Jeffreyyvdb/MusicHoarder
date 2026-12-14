/**
 * Shared auth-recovery flow for iOS offline downloads that failed with `.auth`.
 *
 * Probes the live web session first: if the user is already authenticated (e.g. they refreshed
 * their session in another tab or the native cookie cache was stale), forces `Downloads.open` so
 * the iOS plugin refreshes cookies and retries `.auth` failures in one tap without bouncing
 * through `/login`. If the session is actually expired (401), routes to `/login?reauth=1`.
 */

import { goto } from '$app/navigation';
import { toast } from 'svelte-sonner';
import { fetchCurrentUser } from '#lib/api-client.ts';
import { downloadsStore } from '#lib/stores/downloads.svelte.ts';

export type DownloadAuthRecoveryResult = 'resumed' | 'login' | 'error';

export async function recoverDownloadAuth(): Promise<DownloadAuthRecoveryResult> {
  try {
    const me = await fetchCurrentUser();
    if (!me) {
      await goto('/login?reauth=1');
      return 'login';
    }
    await downloadsStore.open(me.id, { force: true });
    const waitsForWifi = downloadsStore.library.waitsForWifi;
    toast(waitsForWifi ? 'Queued downloads to resume' : 'Resuming downloads', {
      description: waitsForWifi
        ? 'Waiting for Wi-Fi to download.'
        : 'Downloads run over Wi-Fi only.'
    });
    return 'resumed';
  } catch {
    toast.error('Couldn’t resume your downloads');
    return 'error';
  }
}
