import { toast } from 'svelte-sonner';

/** Copies a value to the clipboard and surfaces a consistent confirmation or error toast. */
export async function copyToClipboardWithToast(label: string, value: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(value);
    toast.success(`${label} copied`);
    return true;
  } catch {
    toast.error('Could not copy to the clipboard');
    return false;
  }
}
