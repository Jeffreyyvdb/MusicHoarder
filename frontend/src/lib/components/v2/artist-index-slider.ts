export const ALL_LETTERS: readonly string[] = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ'.split('');

/** The phone index: A–Z, then "#" for names that start with anything else (iOS puts it last). */
export const ARTIST_INDEX_LETTERS: readonly string[] = [...ALL_LETTERS, '#'];

const PAGE_STEP = 5;

export function firstArtistLetter(label: string): string {
  const c = label.trim()[0]?.toUpperCase() ?? '';
  return /[A-Z]/.test(c) ? c : '#';
}

export function artistIndexValueText(letter: string | null): string {
  if (letter === null) return '';
  return letter === '#' ? 'Other names' : `Letter ${letter}`;
}

export interface SliderKeyModifiers {
  ctrlKey: boolean;
  metaKey: boolean;
  altKey: boolean;
}

/**
 * Resolves a keyboard event on the vertical artist index slider to a target populated section index.
 * Returns `null` if the key is not handled or targets an unpopulated letter.
 */
export function resolveSliderKeyIndex(
  sectionLetters: readonly string[],
  currentIndex: number,
  key: string,
  modifiers: SliderKeyModifiers
): number | null {
  if (sectionLetters.length === 0) return null;
  if (modifiers.ctrlKey || modifiers.metaKey || modifiers.altKey) return null;

  const last = sectionLetters.length - 1;
  const clamped = Math.max(0, Math.min(last, currentIndex));

  switch (key) {
    case 'ArrowDown':
      return Math.min(last, clamped + 1);
    case 'ArrowUp':
      return Math.max(0, clamped - 1);
    case 'Home':
      return 0;
    case 'End':
      return last;
    case 'PageDown':
      return Math.min(last, clamped + PAGE_STEP);
    case 'PageUp':
      return Math.max(0, clamped - PAGE_STEP);
    default: {
      if (key.length !== 1) return null;
      const upper = key.toUpperCase();
      if (upper !== '#' && !/^[A-Z]$/.test(upper)) return null;
      const idx = sectionLetters.indexOf(upper);
      return idx >= 0 ? idx : null;
    }
  }
}
