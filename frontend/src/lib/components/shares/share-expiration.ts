import {
  findShareLink,
  updateShareLinkExpiration,
  type ShareLink,
  type ShareScope
} from '#lib/share-links.ts';
import type { ShareTarget } from '#lib/stores/share-sheet.svelte.ts';

export type ExpirationPreset = 'never' | '24h' | '7d' | '30d';

export type ExpirationOption = {
  value: ExpirationPreset;
  label: string;
  ms: number | null;
};

export const EXPIRATION_OPTIONS: readonly ExpirationOption[] = [
  { value: 'never', label: 'Never', ms: null },
  { value: '24h', label: '24h', ms: 24 * 60 * 60 * 1000 },
  { value: '7d', label: '7 days', ms: 7 * 24 * 60 * 60 * 1000 },
  { value: '30d', label: '30 days', ms: 30 * 24 * 60 * 60 * 1000 }
];

export const ACTIVE_LINK_EXPIRY_WARNING =
  'Changing Link expires updates the active link immediately for everyone who has the URL.';

export const EXPIRY_UPDATE_ERROR_MESSAGE = 'Could not update expiry. Tap an option to retry.';

const PUBLIC_LINK_BASE_SUBLABEL = 'Anyone with the URL can stream and read lyrics';

export type ExpirySaveState = 'idle' | 'saving' | 'saved' | 'error';

export type ExpiryStatus = {
  text: string;
  tone: 'muted' | 'saved' | 'error';
};

export type ShareExpirationSnapshot = {
  targetKey: string | null;
  existingLink: ShareLink | null;
  selectedPreset: ExpirationPreset | undefined;
  lastConfirmedPreset: ExpirationPreset | undefined;
  saveState: ExpirySaveState;
  errorMessage: string | null;
};

export function targetKeyOf(target: ShareTarget | null): string | null {
  if (!target) return null;
  return `${target.scope}:${target.scope === 'playlist' ? target.playlistId : target.songId}`;
}

export function formatExpiryDate(iso: string): string {
  return new Date(iso).toLocaleDateString(undefined, { dateStyle: 'medium' });
}

export function getExpiryStatus(state: ShareExpirationSnapshot): ExpiryStatus | null {
  if (!state.existingLink) return null;
  if (state.saveState === 'saving') {
    return { text: 'Saving…', tone: 'muted' };
  }
  if (state.saveState === 'error') {
    return { text: state.errorMessage ?? EXPIRY_UPDATE_ERROR_MESSAGE, tone: 'error' };
  }
  const expiresAtUtc = state.existingLink.expiresAtUtc;
  if (state.saveState === 'saved') {
    return {
      text: expiresAtUtc
        ? `Saved · Expires ${formatExpiryDate(expiresAtUtc)}`
        : 'Saved · Never expires',
      tone: 'saved'
    };
  }
  return {
    text: expiresAtUtc ? `Expires ${formatExpiryDate(expiresAtUtc)}` : 'Never expires',
    tone: 'muted'
  };
}

export function getPublicLinkSublabel(state: ShareExpirationSnapshot): string {
  let prefix: string;
  if (state.selectedPreset === '24h') {
    prefix = 'Expires in 24h';
  } else if (state.selectedPreset === '7d') {
    prefix = 'Expires in 7 days';
  } else if (state.selectedPreset === '30d') {
    prefix = 'Expires in 30 days';
  } else if (state.selectedPreset === 'never') {
    prefix = 'Never expires';
  } else if (state.existingLink?.expiresAtUtc) {
    prefix = `Expires ${formatExpiryDate(state.existingLink.expiresAtUtc)}`;
  } else {
    prefix = 'Never expires';
  }
  return `${prefix} · ${PUBLIC_LINK_BASE_SUBLABEL}`;
}

export function getPublicLinkFooter(scope: ShareScope, hasExistingLink: boolean): string {
  if (hasExistingLink) return ACTIVE_LINK_EXPIRY_WARNING;
  if (scope === 'playlist') {
    return 'Creates a public web link for this live playlist. Anyone with the URL can stream your tracks in playlist order and read lyrics.';
  }
  if (scope === 'album') {
    return 'Creates a public web link for the full album. Anyone with the URL can stream it and read lyrics.';
  }
  return 'Creates a public web link for this song only. Anyone with the URL can stream it and read lyrics.';
}

export function getSheetActionLabel(hasExistingLink: boolean): 'Done' | 'Close' {
  return hasExistingLink ? 'Done' : 'Close';
}

export function createInitialSnapshot(
  target: ShareTarget | null = null,
  initialLink: ShareLink | null = null
): ShareExpirationSnapshot {
  const initialPreset: ExpirationPreset | undefined = initialLink
    ? initialLink.expiresAtUtc
      ? undefined
      : 'never'
    : 'never';
  return {
    targetKey: targetKeyOf(target),
    existingLink: initialLink,
    selectedPreset: initialPreset,
    lastConfirmedPreset: initialPreset,
    saveState: 'idle',
    errorMessage: null
  };
}

export type ShareExpirationDeps = {
  findLink?: typeof findShareLink;
  updateExpiration?: typeof updateShareLinkExpiration;
  now?: () => number;
  onChange?: (snapshot: ShareExpirationSnapshot) => void;
};

export function createShareExpirationController(deps: ShareExpirationDeps = {}) {
  const findLink = deps.findLink ?? findShareLink;
  const updateExpiration = deps.updateExpiration ?? updateShareLinkExpiration;
  const now = deps.now ?? (() => Date.now());
  const onChange = deps.onChange;

  let currentTarget: ShareTarget | null = null;
  let loadSeq = 0;
  let saveSeq = 0;
  let touchedBeforeLoad = false;
  let snapshot: ShareExpirationSnapshot = createInitialSnapshot();

  function emit(next: ShareExpirationSnapshot) {
    snapshot = next;
    onChange?.(snapshot);
  }

  function reset() {
    loadSeq += 1;
    saveSeq += 1;
    currentTarget = null;
    touchedBeforeLoad = false;
    emit(createInitialSnapshot());
  }

  function computeExpiryArgs(preset: ExpirationPreset): {
    expiresAtUtc?: string;
    clearExpiration?: boolean;
  } {
    const option = EXPIRATION_OPTIONS.find((opt) => opt.value === preset);
    if (option?.ms != null) {
      return { expiresAtUtc: new Date(now() + option.ms).toISOString() };
    }
    return { clearExpiration: true };
  }

  async function persistPreset(
    target: ShareTarget,
    known: ShareLink,
    preset: ExpirationPreset,
    key: string
  ): Promise<void> {
    const seq = ++saveSeq;
    emit({
      ...snapshot,
      selectedPreset: preset,
      saveState: 'saving',
      errorMessage: null
    });
    const expiryArgs = computeExpiryArgs(preset);
    try {
      const updated = await updateExpiration({
        known,
        songId: target.songId,
        playlistId: target.playlistId,
        scope: target.scope,
        ...expiryArgs
      });
      if (seq !== saveSeq || snapshot.targetKey !== key) return;
      emit({
        ...snapshot,
        existingLink: updated,
        selectedPreset: preset,
        lastConfirmedPreset: preset,
        saveState: 'saved',
        errorMessage: null
      });
    } catch {
      if (seq !== saveSeq || snapshot.targetKey !== key) return;
      emit({
        ...snapshot,
        selectedPreset: snapshot.lastConfirmedPreset,
        saveState: 'error',
        errorMessage: EXPIRY_UPDATE_ERROR_MESSAGE
      });
    }
  }

  async function load(target: ShareTarget, initialLink?: ShareLink | null): Promise<void> {
    const seq = ++loadSeq;
    saveSeq += 1;
    currentTarget = target;
    touchedBeforeLoad = false;
    const key = targetKeyOf(target)!;
    emit(createInitialSnapshot(target, initialLink ?? null));

    if (initialLink !== undefined) return;

    const link = await findLink(target.lookupSongIds, target.scope);
    if (seq !== loadSeq || snapshot.targetKey !== key) return;

    if (!link) {
      // Preserve any preset the user tapped while lookup was in flight.
      if (!touchedBeforeLoad) {
        emit({
          ...snapshot,
          existingLink: null,
          selectedPreset: 'never',
          lastConfirmedPreset: 'never',
          saveState: 'idle',
          errorMessage: null
        });
      }
      return;
    }

    const confirmedPreset: ExpirationPreset | undefined = link.expiresAtUtc ? undefined : 'never';
    if (touchedBeforeLoad && snapshot.selectedPreset) {
      const pendingPreset = snapshot.selectedPreset;
      emit({
        ...snapshot,
        existingLink: link,
        lastConfirmedPreset: confirmedPreset
      });
      await persistPreset(target, link, pendingPreset, key);
      return;
    }

    emit({
      ...snapshot,
      existingLink: link,
      selectedPreset: confirmedPreset,
      lastConfirmedPreset: confirmedPreset,
      saveState: 'idle',
      errorMessage: null
    });
  }

  function selectPreset(preset: ExpirationPreset): Promise<void> {
    const target = currentTarget;
    if (!target || !snapshot.targetKey) return Promise.resolve();

    if (!snapshot.existingLink) {
      touchedBeforeLoad = true;
      emit({
        ...snapshot,
        selectedPreset: preset,
        lastConfirmedPreset: preset,
        saveState: 'idle',
        errorMessage: null
      });
      return Promise.resolve();
    }

    return persistPreset(target, snapshot.existingLink, preset, snapshot.targetKey);
  }

  function getPublicLinkOptions(): {
    known: ShareLink | null;
    expiresAtUtc?: string;
    clearExpiration?: boolean;
  } {
    if (snapshot.existingLink) {
      // Expiration edits on active links are saved live; avoid redundant POSTs on share tap.
      return { known: snapshot.existingLink };
    }
    const preset = snapshot.selectedPreset ?? 'never';
    const option = EXPIRATION_OPTIONS.find((opt) => opt.value === preset);
    const expiresAtUtc = option?.ms != null ? new Date(now() + option.ms).toISOString() : undefined;
    return {
      known: null,
      expiresAtUtc
    };
  }

  return {
    get snapshot() {
      return snapshot;
    },
    load,
    reset,
    selectPreset,
    getPublicLinkOptions
  };
}
