import { describe, expect, it } from 'vitest';
import { firstArtistLetter, resolveSliderKeyIndex } from './artist-index-slider.ts';

const NO_MODS = { ctrlKey: false, metaKey: false, altKey: false };

describe('artist-index-slider helpers', () => {
  it('classifies A-Z and non-alphabetic labels under #', () => {
    expect(firstArtistLetter('Aphex Twin')).toBe('A');
    expect(firstArtistLetter('  boards of canada')).toBe('B');
    expect(firstArtistLetter('100 gecs')).toBe('#');
    expect(firstArtistLetter('!!!')).toBe('#');
    expect(firstArtistLetter('')).toBe('#');
  });

  it('navigates populated sections with Arrow, Home, End, and Page keys', () => {
    const sections = ['A', 'C', 'F', 'K', 'M', 'R', 'T', 'Z', '#'];

    expect(resolveSliderKeyIndex(sections, 0, 'ArrowDown', NO_MODS)).toBe(1);
    expect(resolveSliderKeyIndex(sections, 0, 'ArrowUp', NO_MODS)).toBe(0);
    expect(resolveSliderKeyIndex(sections, 8, 'ArrowDown', NO_MODS)).toBe(8);
    expect(resolveSliderKeyIndex(sections, 8, 'ArrowUp', NO_MODS)).toBe(7);
    expect(resolveSliderKeyIndex(sections, 4, 'Home', NO_MODS)).toBe(0);
    expect(resolveSliderKeyIndex(sections, 1, 'End', NO_MODS)).toBe(8);
    expect(resolveSliderKeyIndex(sections, 1, 'PageDown', NO_MODS)).toBe(6);
    expect(resolveSliderKeyIndex(sections, 6, 'PageDown', NO_MODS)).toBe(8);
    expect(resolveSliderKeyIndex(sections, 7, 'PageUp', NO_MODS)).toBe(2);
    expect(resolveSliderKeyIndex(sections, 2, 'PageUp', NO_MODS)).toBe(0);
  });

  it('supports case-insensitive letter and # typeahead for populated sections only', () => {
    const sections = ['A', 'M', 'Z', '#'];

    expect(resolveSliderKeyIndex(sections, 0, 'm', NO_MODS)).toBe(1);
    expect(resolveSliderKeyIndex(sections, 0, 'Z', NO_MODS)).toBe(2);
    expect(resolveSliderKeyIndex(sections, 0, '#', NO_MODS)).toBe(3);
    expect(resolveSliderKeyIndex(sections, 0, 'b', NO_MODS)).toBeNull();
    expect(resolveSliderKeyIndex(sections, 0, 'Enter', NO_MODS)).toBeNull();
    expect(resolveSliderKeyIndex(sections, 0, 'm', { ...NO_MODS, ctrlKey: true })).toBeNull();
    expect(
      resolveSliderKeyIndex(sections, 0, 'ArrowDown', { ...NO_MODS, metaKey: true })
    ).toBeNull();
    expect(resolveSliderKeyIndex([], 0, 'ArrowDown', NO_MODS)).toBeNull();
  });
});
