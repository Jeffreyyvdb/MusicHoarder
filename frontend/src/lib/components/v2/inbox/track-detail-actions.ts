import { toast } from 'svelte-sonner';
import { copyQualitySongDossier } from '#lib/api-client.ts';

export async function copySongDossierWithToast(songId: number): Promise<void> {
  try {
    await copyQualitySongDossier(songId);
    toast.success('Copied dossier to clipboard — paste into an AI assistant for a second opinion');
  } catch (e) {
    toast.error(e instanceof Error ? e.message : 'Copy failed');
  }
}
