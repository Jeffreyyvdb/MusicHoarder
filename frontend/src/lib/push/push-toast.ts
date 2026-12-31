import { toast } from 'svelte-sonner';
import { isNativeShell } from '#lib/native/shell.ts';
import { pushUnblockHint, type PushState } from '#lib/push/web-push.ts';

/** Say what turning notifications on came to. Blocked ones are unblocked where they were blocked. */
export function toastPushResult(state: PushState): void {
  if (state === 'on') toast.success('Notifications are on');
  else if (state === 'denied')
    toast.error(`Notifications are blocked. ${pushUnblockHint(isNativeShell())}`);
  else if (state === 'unavailable') toast.error('Notifications are turned off.');
}
