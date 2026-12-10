import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import type { GroupSummary } from '#lib/api-client.ts';
import LibraryArtistsGridV2 from './LibraryArtistsGridV2.svelte';
import {
  ARTIST_INDEX_LETTERS,
  artistIndexValueText,
  firstArtistLetter,
  resolveSliderKeyIndex
} from './artist-index-slider.ts';

const NO_MODS = { ctrlKey: false, metaKey: false, altKey: false };

describe('artist-index-slider helpers', () => {
  it('classifies A-Z and non-alphabetic labels under #', () => {
    expect(firstArtistLetter('Aphex Twin')).toBe('A');
    expect(firstArtistLetter('  boards of canada')).toBe('B');
    expect(firstArtistLetter('100 gecs')).toBe('#');
    expect(firstArtistLetter('!!!')).toBe('#');
    expect(firstArtistLetter('')).toBe('#');
  });

  it('formats accessible valuetext for letters, #, and null', () => {
    expect(artistIndexValueText('A')).toBe('Letter A');
    expect(artistIndexValueText('Z')).toBe('Letter Z');
    expect(artistIndexValueText('#')).toBe('Other names');
    expect(artistIndexValueText(null)).toBe('');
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

  it('exposes all 27 iOS index letters A-Z plus #', () => {
    expect(ARTIST_INDEX_LETTERS).toHaveLength(27);
    expect(ARTIST_INDEX_LETTERS[0]).toBe('A');
    expect(ARTIST_INDEX_LETTERS[26]).toBe('#');
  });
});

let mockIsMobile = true;

vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return mockIsMobile;
    }
  }
}));

describe('LibraryArtistsGridV2 mobile spatial slider markup', () => {
  it('renders a single vertical role="slider" with 27 aria-hidden markers and zero buttons on mobile', () => {
    mockIsMobile = true;

    const letters = [
      'A',
      'B',
      'C',
      'D',
      'E',
      'F',
      'G',
      'H',
      'I',
      'J',
      'K',
      'L',
      'M',
      'N',
      'O',
      'P',
      'Q',
      'R',
      'S',
      'T',
      '1'
    ];
    const groups: GroupSummary[] = letters.map((l, idx) => ({
      key: `artist-${idx}`,
      label: `${l} Artist ${idx}`,
      albumCount: 2,
      trackCount: 10,
      byteSize: 0,
      durationSeconds: 0,
      coverUrl: null,
      coverArtist: `${l} Artist ${idx}`,
      coverTitle: 'Album'
    }));

    const rendered = render(LibraryArtistsGridV2, {
      props: {
        groups,
        hrefFor: (g: GroupSummary) => `/library?artist=${encodeURIComponent(g.label)}`
      }
    });

    expect(rendered.body).toContain('role="slider"');
    expect(rendered.body).toContain('tabindex="0"');
    expect(rendered.body).toContain('aria-orientation="vertical"');
    expect(rendered.body).toContain('aria-label="Artist index"');
    expect(rendered.body).toContain('aria-valuemin="0"');
    expect(rendered.body).toContain(`aria-valuemax="${letters.length - 1}"`);
    expect(rendered.body).toContain('aria-valuenow="0"');
    expect(rendered.body).toContain('aria-valuetext="Letter A"');
    expect(rendered.body).toContain('w-11');

    const sliderStart = rendered.body.indexOf('role="slider"');
    const sliderMarkup = rendered.body.slice(sliderStart);
    expect(sliderMarkup).not.toContain('<button');
    expect(sliderMarkup.match(/data-index-letter="/g)).toHaveLength(27);
    expect(sliderMarkup.match(/aria-hidden="true"/g)?.length).toBeGreaterThanOrEqual(27);
  });

  it('keeps the desktop letter filter bar intact when not compact', () => {
    mockIsMobile = false;

    const groups: GroupSummary[] = [
      {
        key: 'artist-1',
        label: 'Aphex Twin',
        albumCount: 4,
        trackCount: 40,
        byteSize: 0,
        durationSeconds: 0,
        coverUrl: null,
        coverArtist: 'Aphex Twin',
        coverTitle: 'Selected Ambient Works'
      }
    ];

    const rendered = render(LibraryArtistsGridV2, {
      props: {
        groups,
        hrefFor: (g: GroupSummary) => `/library?artist=${encodeURIComponent(g.label)}`
      }
    });

    expect(rendered.body).not.toContain('role="slider"');
    expect(rendered.body).toContain('aria-label="Filter by letter"');
    expect(rendered.body).toContain('min-h-7 min-w-7');
  });
});
