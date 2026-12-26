import { MAX_COVER_BYTES } from './metadata-edit-helpers.ts';

export { MAX_COVER_BYTES };
export const MAX_DESCRIPTION_LENGTH = 500;
export const COVER_TOO_LARGE_ERROR = 'Cover image must be 10 MB or smaller.';

export type PendingCoverEdit =
  | { kind: 'none' }
  | { kind: 'upload'; file: File; previewUrl: string }
  | { kind: 'remove' };

export type PlaylistSaveResult = {
  metadataChanged: boolean;
  coverAction: 'none' | 'upload' | 'remove';
};

export type ObjectUrlApi = {
  createObjectURL: (obj: Blob) => string;
  revokeObjectURL: (url: string) => void;
};

export type PlaylistNameSheetDraft = {
  baselineName: string;
  baselineDescription: string;
  name: string;
  description: string;
  allowDescription: boolean;
  pendingCover: PendingCoverEdit;
  saving: boolean;
  error: string | null;
  coverError: string | null;
};

export type CommitPlaylistHandlers = {
  onsubmit: (name: string, description?: string) => Promise<void>;
  onUploadCover?: (file: File) => Promise<void>;
  onRemoveCover?: () => Promise<void>;
};

export type CommitPlaylistOutcome =
  | { ok: true; draft: PlaylistNameSheetDraft; result: PlaylistSaveResult }
  | { ok: false; draft: PlaylistNameSheetDraft };

function revokePendingPreview(pending: PendingCoverEdit, urlApi: ObjectUrlApi): void {
  if (pending.kind === 'upload') {
    urlApi.revokeObjectURL(pending.previewUrl);
  }
}

export function createPlaylistNameDraft(opts: {
  initialName: string;
  initialDescription: string;
  allowDescription: boolean;
}): PlaylistNameSheetDraft {
  return {
    baselineName: opts.initialName,
    baselineDescription: opts.initialDescription,
    name: opts.initialName,
    description: opts.initialDescription,
    allowDescription: opts.allowDescription,
    pendingCover: { kind: 'none' },
    saving: false,
    error: null,
    coverError: null
  };
}

export function hasNameChanged(draft: PlaylistNameSheetDraft): boolean {
  return draft.name.trim() !== draft.baselineName.trim();
}

export function hasDescriptionChanged(draft: PlaylistNameSheetDraft): boolean {
  return draft.allowDescription && draft.description.trim() !== draft.baselineDescription.trim();
}

export function hasMetadataChanged(draft: PlaylistNameSheetDraft): boolean {
  return hasNameChanged(draft) || hasDescriptionChanged(draft);
}

export function hasCoverChanged(draft: PlaylistNameSheetDraft): boolean {
  return draft.pendingCover.kind !== 'none';
}

export function canSavePlaylistDraft(draft: PlaylistNameSheetDraft): boolean {
  return (
    !draft.saving &&
    draft.name.trim().length > 0 &&
    (hasMetadataChanged(draft) || hasCoverChanged(draft))
  );
}

export function resolveEffectiveCoverUrl(
  draft: PlaylistNameSheetDraft,
  resolvedServerCoverUrl: string | null
): string | null {
  if (draft.pendingCover.kind === 'upload') return draft.pendingCover.previewUrl;
  if (draft.pendingCover.kind === 'remove') return null;
  return resolvedServerCoverUrl;
}

export function stageCoverFile(
  draft: PlaylistNameSheetDraft,
  file: File,
  urlApi: ObjectUrlApi = URL
): PlaylistNameSheetDraft {
  if (file.size > MAX_COVER_BYTES) {
    return {
      ...draft,
      coverError: COVER_TOO_LARGE_ERROR
    };
  }
  revokePendingPreview(draft.pendingCover, urlApi);
  const previewUrl = urlApi.createObjectURL(file);
  return {
    ...draft,
    pendingCover: { kind: 'upload', file, previewUrl },
    coverError: null,
    error: null
  };
}

export function stageCoverRemoval(
  draft: PlaylistNameSheetDraft,
  urlApi: ObjectUrlApi = URL
): PlaylistNameSheetDraft {
  revokePendingPreview(draft.pendingCover, urlApi);
  return {
    ...draft,
    pendingCover: { kind: 'remove' },
    coverError: null,
    error: null
  };
}

export function undoCoverEdit(
  draft: PlaylistNameSheetDraft,
  urlApi: ObjectUrlApi = URL
): PlaylistNameSheetDraft {
  revokePendingPreview(draft.pendingCover, urlApi);
  return {
    ...draft,
    pendingCover: { kind: 'none' },
    coverError: null,
    error: null
  };
}

export function discardPlaylistDraft(
  draft: PlaylistNameSheetDraft,
  urlApi: ObjectUrlApi = URL
): PlaylistNameSheetDraft {
  revokePendingPreview(draft.pendingCover, urlApi);
  return {
    ...draft,
    pendingCover: { kind: 'none' },
    saving: false,
    error: null,
    coverError: null
  };
}

export async function commitPlaylistDraft(
  draft: PlaylistNameSheetDraft,
  handlers: CommitPlaylistHandlers,
  urlApi: ObjectUrlApi = URL
): Promise<CommitPlaylistOutcome> {
  const metadataChanged = hasMetadataChanged(draft);
  const coverAction = draft.pendingCover.kind;
  let next: PlaylistNameSheetDraft = {
    ...draft,
    error: null,
    coverError: null
  };

  if (metadataChanged) {
    const trimmedName = next.name.trim();
    const trimmedDescription = next.allowDescription ? next.description.trim() : undefined;
    try {
      await handlers.onsubmit(trimmedName, trimmedDescription);
      next = {
        ...next,
        baselineName: trimmedName,
        baselineDescription:
          trimmedDescription !== undefined ? trimmedDescription : next.baselineDescription
      };
    } catch (err) {
      return {
        ok: false,
        draft: {
          ...next,
          error: err instanceof Error ? err.message : 'Something went wrong.'
        }
      };
    }
  }

  if (next.pendingCover.kind === 'upload' && handlers.onUploadCover) {
    try {
      await handlers.onUploadCover(next.pendingCover.file);
      revokePendingPreview(next.pendingCover, urlApi);
      next = {
        ...next,
        pendingCover: { kind: 'none' }
      };
    } catch (err) {
      return {
        ok: false,
        draft: {
          ...next,
          coverError: err instanceof Error ? err.message : 'Could not upload cover image.'
        }
      };
    }
  } else if (next.pendingCover.kind === 'remove' && handlers.onRemoveCover) {
    try {
      await handlers.onRemoveCover();
      next = {
        ...next,
        pendingCover: { kind: 'none' }
      };
    } catch (err) {
      return {
        ok: false,
        draft: {
          ...next,
          coverError: err instanceof Error ? err.message : 'Could not remove cover image.'
        }
      };
    }
  }

  return {
    ok: true,
    draft: next,
    result: { metadataChanged, coverAction }
  };
}
