import { describe, expect, it, vi, beforeEach } from 'vitest';

const copyQualitySongDossier = vi.fn<(songId: number) => Promise<void>>();
const toastSuccess = vi.fn();
const toastError = vi.fn();

vi.mock('#lib/api-client.ts', () => ({
  copyQualitySongDossier: (songId: number) => copyQualitySongDossier(songId)
}));

vi.mock('svelte-sonner', () => ({
  toast: {
    success: (...args: unknown[]) => toastSuccess(...args),
    error: (...args: unknown[]) => toastError(...args)
  }
}));

import { copySongDossierWithToast } from './track-detail-actions';

describe('copySongDossierWithToast', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it('copies the song dossier and shows a success toast', async () => {
    copyQualitySongDossier.mockResolvedValueOnce(undefined);

    await copySongDossierWithToast(42);

    expect(copyQualitySongDossier).toHaveBeenCalledWith(42);
    expect(toastSuccess).toHaveBeenCalledWith(
      'Copied dossier to clipboard — paste into an AI assistant for a second opinion'
    );
    expect(toastError).not.toHaveBeenCalled();
  });

  it('shows the error message when copying fails with an Error', async () => {
    copyQualitySongDossier.mockRejectedValueOnce(new Error('Clipboard blocked'));

    await copySongDossierWithToast(7);

    expect(toastError).toHaveBeenCalledWith('Clipboard blocked');
    expect(toastSuccess).not.toHaveBeenCalled();
  });

  it('falls back to a generic error toast for non-Error rejections', async () => {
    copyQualitySongDossier.mockRejectedValueOnce('denied');

    await copySongDossierWithToast(7);

    expect(toastError).toHaveBeenCalledWith('Copy failed');
    expect(toastSuccess).not.toHaveBeenCalled();
  });
});
