import { toast } from 'svelte-sonner';
import { APP_UPDATE_TOAST_ID, reloadApp } from '#lib/app-update.ts';

/** Says why a lazily loaded view did not open: a deploy replaced its code, or it failed to load. */
export function toastLoadFailure(errorMessage: string, updateReady: boolean) {
  if (!updateReady) {
    toast.error(errorMessage);
    return;
  }
  toast('MusicHoarder was updated', {
    id: APP_UPDATE_TOAST_ID,
    description: 'Refresh to open that view.',
    duration: Infinity,
    action: { label: 'Refresh', onClick: reloadApp }
  });
}
