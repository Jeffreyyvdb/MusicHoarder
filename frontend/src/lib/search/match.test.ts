import { describe, expect, it, vi } from 'vitest';
import {
  filterBySearch,
  filterRowsBySearch,
  indexForSearch,
  matchesTerms,
  normalizeFields,
  normalizeForSearch,
  rankBySearch,
  rankRowsBySearch,
  rankRowsBySearchWithCount,
  scoreFields,
  searchTerms,
  type SearchEntry
} from './match';
import { matchesQuery } from './match-query.fixture.ts';

/*
 * The cases here are the bugs that motivated the module — a real library's punctuation, a real
 * person's typing. `android/app/src/test/java/com/musichoarder/app/data/SearchMatchTest.kt` mirrors
 * them so the two clients can never disagree about what a query finds.
 */

describe('normalizeForSearch', () => {
  it('folds punctuation, case and diacritics', () => {
    expect(normalizeForSearch('Best Friend (with Fall Out Boy)')).toBe(
      'best friend with fall out boy'
    );
    expect(normalizeForSearch('Beyoncé')).toBe('beyonce');
    expect(normalizeForSearch('  Hip-Hop   /  Rap ')).toBe('hip hop rap');
  });

  it('drops apostrophes instead of splitting on them', () => {
    expect(normalizeForSearch("Girl's Best Friend")).toBe('girls best friend');
    expect(normalizeForSearch('Get Rich Or Die Tryin’')).toBe('get rich or die tryin');
  });

  it('keeps digits and non-Latin letters', () => {
    expect(normalizeForSearch('The Party Never Ends 2.0')).toBe('the party never ends 2 0');
    expect(normalizeForSearch('Пикник')).toBe('пикник');
  });
});

describe('matchesTerms', () => {
  const song = normalizeFields(
    'Best Friend (with Fall Out Boy)',
    'Juice WRLD, Fall Out Boy',
    'The Party Never Ends 2.0'
  );

  it('matches terms spread over different fields, in any order', () => {
    expect(matchesTerms(song, searchTerms('juice best friend'))).toBe(true);
    expect(matchesTerms(song, searchTerms('party best friend'))).toBe(true);
  });

  it('still requires every term', () => {
    expect(matchesTerms(song, searchTerms('best friend drake'))).toBe(false);
  });

  it('matches mid-word fragments', () => {
    expect(matchesTerms(song, searchTerms('wrld'))).toBe(true);
    expect(matchesTerms(song, searchTerms('riend'))).toBe(true);
  });

  it('ignores null and empty fields', () => {
    expect(matchesQuery('unknown', 'Title', null, undefined)).toBe(false);
    expect(matchesQuery('title', 'Title', null)).toBe(true);
  });
});

describe('scoreFields', () => {
  const terms = searchTerms('best friend');
  const score = (title: string, artist: string, album = '') =>
    scoreFields(normalizeFields(title, artist, album), terms);

  it('puts an exact title above a title that merely starts with the query', () => {
    expect(score('Best Friend', '50 Cent')).toBeGreaterThan(
      score('Best Friend (with Fall Out Boy)', 'Juice WRLD')
    );
  });

  it('puts a title prefix above a match in the middle of a title', () => {
    expect(score('Best Friend (Remix)', '50 Cent and Olivia')).toBeGreaterThan(
      score("Girl's Best Friend (feat. Ty Dolla $ign)", '2 Chainz')
    );
  });

  it('weights the title over the artist and the album', () => {
    expect(score('Best Friend', 'Someone')).toBeGreaterThan(
      score('Some Song', 'Best Friend', 'Whatever')
    );
  });

  it('scores a phrase hit above the same words scattered', () => {
    expect(score('Best Friend Forever', 'Nobody')).toBeGreaterThan(
      score('Friend Of My Best Days', 'Nobody')
    );
  });
});

describe('rankBySearch', () => {
  type Row = { title: string; artist: string; album: string };
  const rows: Row[] = [
    { title: "Girl's Best Friend (feat. Ty Dolla $ign)", artist: '2 Chainz', album: 'Rap or Go' },
    { title: 'Best Friend', artist: '50 Cent', album: 'Get Rich Or Die Tryin’' },
    { title: 'Best Friend (Remix)', artist: '50 Cent and Olivia', album: 'Best Of 50 Cent' },
    { title: 'Best Friend (feat. Tory Lanez)', artist: 'A Boogie', album: 'International Artist' },
    { title: 'Need a Best Friend', artist: 'A Boogie', album: 'Hoodie SZN' },
    { title: 'Already Best Friends', artist: 'Jack Harlow', album: 'Thats What They All Say' },
    {
      title: 'Best Friend (with Fall Out Boy)',
      artist: 'Juice WRLD, Fall Out Boy',
      album: 'TPNE 2.0'
    }
  ];
  const index = indexForSearch(rows, (r) => [r.title, r.artist, r.album]);

  it('finds the track the old search could not express', () => {
    expect(
      rankBySearch(index, searchTerms('best friend with fall out'), 8).map((r) => r.title)
    ).toEqual(['Best Friend (with Fall Out Boy)']);
  });

  it('filterBySearch keeps every match, in list order, and passes an empty query through', () => {
    expect(filterBySearch(index, searchTerms('best friend')).map((r) => r.title)).toEqual([
      "Girl's Best Friend (feat. Ty Dolla $ign)",
      'Best Friend',
      'Best Friend (Remix)',
      'Best Friend (feat. Tory Lanez)',
      'Need a Best Friend',
      // Plural: "friend" is found inside "Friends", so the row is a match like any other.
      'Already Best Friends',
      'Best Friend (with Fall Out Boy)'
    ]);
    expect(filterBySearch(index, searchTerms(''))).toHaveLength(rows.length);
  });

  it('breaks top-k ties by score desc, haystack length asc, then index order asc', () => {
    const tiedRows = [
      { id: 'long-first', title: 'Alpha Beta', artist: 'Very Long Artist Name', album: '' },
      { id: 'short-first', title: 'Alpha Beta', artist: 'Z', album: '' },
      { id: 'short-second', title: 'Alpha Beta', artist: 'Y', album: '' },
      { id: 'short-third', title: 'Alpha Beta', artist: 'X', album: '' },
      { id: 'exact', title: 'Alpha', artist: 'Longer Artist Name Here', album: '' }
    ];
    const tiedIndex = indexForSearch(tiedRows, (r) => [r.title, r.artist, r.album]);
    const terms = searchTerms('alpha');
    const full = rankBySearch(tiedIndex, terms, Infinity);

    expect(full.map((r) => r.id)).toEqual([
      'exact',
      'short-first',
      'short-second',
      'short-third',
      'long-first'
    ]);
    for (let k = 1; k <= tiedRows.length; k++) {
      expect(rankBySearch(tiedIndex, terms, k).map((r) => r.id)).toEqual(
        full.slice(0, k).map((r) => r.id)
      );
    }
  });

  it('handles limit <= 0, fractional limits, and limit === Infinity', () => {
    const terms = searchTerms('best friend');
    expect(rankBySearch(index, terms, 0)).toEqual([]);
    expect(rankBySearch(index, terms, -5)).toEqual([]);
    expect(rankBySearch(index, terms, 0.5)).toEqual([]);
    expect(rankBySearch(index, terms, Number.NaN)).toEqual([]);
    expect(rankBySearch(index, terms, Infinity)).toHaveLength(rows.length);
    expect(rankBySearch(index, terms, rows.length + 10)).toEqual(
      rankBySearch(index, terms, Infinity)
    );
  });
});

describe('indexForSearch WeakMap caching', () => {
  it('reuses cached entries for unchanged rows and only recomputes replaced rows', () => {
    type Row = { id: number; title: string; artist: string };
    const r0: Row = { id: 0, title: 'Best Friend', artist: '50 Cent' };
    const r1: Row = { id: 1, title: 'Beyoncé', artist: 'Halo' };
    const r2: Row = { id: 2, title: 'Lucid Dreams', artist: 'Juice WRLD' };
    const cache = new WeakMap<Row, SearchEntry<Row>>();
    const fieldsOf = vi.fn((r: Row) => [r.title, r.artist]);

    const first = indexForSearch([r0, r1, r2], fieldsOf, cache);
    expect(fieldsOf).toHaveBeenCalledTimes(3);

    fieldsOf.mockClear();
    const second = indexForSearch([r0, r1, r2], fieldsOf, cache);
    expect(fieldsOf).toHaveBeenCalledTimes(0);
    expect(second[0]).toBe(first[0]);
    expect(second[1]).toBe(first[1]);
    expect(second[2]).toBe(first[2]);

    // Replacing one row object recomputes only that row while keeping cached hits for the rest.
    fieldsOf.mockClear();
    const r1Updated: Row = { id: 1, title: 'Crazy In Love', artist: 'Beyoncé' };
    const third = indexForSearch([r0, r1Updated, r2], fieldsOf, cache);
    expect(fieldsOf).toHaveBeenCalledTimes(1);
    expect(fieldsOf).toHaveBeenCalledWith(r1Updated);
    expect(third[0]).toBe(first[0]);
    expect(third[1]).not.toBe(first[1]);
    expect(third[1].fields).toEqual(['crazy in love', 'beyonce']);
    expect(third[2]).toBe(first[2]);
  });
});

describe('filterRowsBySearch and rankRowsBySearch', () => {
  type Row = { id: number; title: string; artist: string; album: string };
  const sampleRows: Row[] = [
    {
      id: 0,
      title: "Girl's Best Friend (feat. Ty Dolla $ign)",
      artist: '2 Chainz',
      album: 'Rap or Go'
    },
    { id: 1, title: 'Best Friend', artist: '50 Cent', album: 'Get Rich Or Die Tryin’' },
    { id: 2, title: 'Best Friend (Remix)', artist: '50 Cent and Olivia', album: 'Best Of 50 Cent' },
    { id: 3, title: 'Beyoncé Medley', artist: 'Beyoncé', album: 'Renaissance' },
    {
      id: 4,
      title: 'Best Friend (with Fall Out Boy)',
      artist: 'Juice WRLD, Fall Out Boy',
      album: 'TPNE 2.0'
    }
  ];

  it('skips fieldsOf and normalization on empty, whitespace, and punctuation-only queries', () => {
    const cache = new WeakMap<Row, SearchEntry<Row>>();
    const fieldsOf = vi.fn((r: Row) => [r.title, r.artist, r.album]);

    for (const emptyQuery of ['', '   ', '!!!', [] as string[]]) {
      const filtered = filterRowsBySearch(sampleRows, emptyQuery, fieldsOf, cache);
      expect(filtered).toBe(sampleRows);

      const ranked = rankRowsBySearch(sampleRows, emptyQuery, fieldsOf, 3, cache);
      expect(ranked).toEqual(sampleRows.slice(0, 3));
      expect(ranked).not.toBe(sampleRows);
    }

    expect(fieldsOf).not.toHaveBeenCalled();
    for (const row of sampleRows) expect(cache.has(row)).toBe(false);
  });

  it('matches filterBySearch and rankBySearch output exactly across queries and limits', () => {
    const index = indexForSearch(sampleRows, (r) => [r.title, r.artist, r.album]);
    const cache = new WeakMap<Row, SearchEntry<Row>>();
    const queries = [
      'best friend',
      'beyonce',
      'juice best friend',
      'girls',
      'best friend with fall out',
      'nonexistent'
    ];

    for (const query of queries) {
      const terms = searchTerms(query);
      expect(
        filterRowsBySearch(sampleRows, query, (r) => [r.title, r.artist, r.album], cache)
      ).toEqual(filterBySearch(index, terms));
      expect(
        filterRowsBySearch(sampleRows, terms, (r) => [r.title, r.artist, r.album], cache)
      ).toEqual(filterBySearch(index, terms));

      for (const limit of [1, 2, 3, sampleRows.length, Infinity]) {
        expect(
          rankRowsBySearch(sampleRows, query, (r) => [r.title, r.artist, r.album], limit, cache)
        ).toEqual(rankBySearch(index, terms, limit));
        expect(
          rankRowsBySearch(sampleRows, terms, (r) => [r.title, r.artist, r.album], limit, cache)
        ).toEqual(rankBySearch(index, terms, limit));
      }
    }
  });
});

describe('rankRowsBySearchWithCount', () => {
  type Row = { id: number; title: string; artist: string; album: string };
  const sampleRows: Row[] = [
    {
      id: 0,
      title: "Girl's Best Friend (feat. Ty Dolla $ign)",
      artist: '2 Chainz',
      album: 'Rap or Go'
    },
    { id: 1, title: 'Best Friend', artist: '50 Cent', album: 'Get Rich Or Die Tryin’' },
    { id: 2, title: 'Best Friend (Remix)', artist: '50 Cent and Olivia', album: 'Best Of 50 Cent' },
    { id: 3, title: 'Beyoncé Medley', artist: 'Beyoncé', album: 'Renaissance' },
    {
      id: 4,
      title: 'Best Friend (with Fall Out Boy)',
      artist: 'Juice WRLD, Fall Out Boy',
      album: 'TPNE 2.0'
    }
  ];

  it('short-circuits empty, whitespace, and punctuation-only queries without calling fieldsOf', () => {
    const cache = new WeakMap<Row, SearchEntry<Row>>();
    const fieldsOf = vi.fn((r: Row) => [r.title, r.artist, r.album]);

    for (const emptyQuery of ['', '   ', '!!!', [] as string[]]) {
      expect(rankRowsBySearchWithCount(sampleRows, emptyQuery, fieldsOf, 3, cache)).toEqual({
        items: sampleRows.slice(0, 3),
        totalMatches: sampleRows.length
      });
      expect(rankRowsBySearchWithCount(sampleRows, emptyQuery, fieldsOf, 0, cache)).toEqual({
        items: [],
        totalMatches: sampleRows.length
      });
      expect(
        rankRowsBySearchWithCount(sampleRows, emptyQuery, fieldsOf, Number.NaN, cache)
      ).toEqual({
        items: [],
        totalMatches: sampleRows.length
      });
      expect(rankRowsBySearchWithCount(sampleRows, emptyQuery, fieldsOf, Infinity, cache)).toEqual({
        items: sampleRows,
        totalMatches: sampleRows.length
      });
    }

    expect(fieldsOf).not.toHaveBeenCalled();
    for (const row of sampleRows) expect(cache.has(row)).toBe(false);
  });

  it('matches filterBySearch length and rankBySearch order across queries and limits', () => {
    const index = indexForSearch(sampleRows, (r) => [r.title, r.artist, r.album]);
    const cache = new WeakMap<Row, SearchEntry<Row>>();
    const queries = [
      'best friend',
      'beyonce',
      'juice best friend',
      'girls',
      'best friend with fall out',
      'nonexistent'
    ];

    for (const query of queries) {
      const terms = searchTerms(query);
      const expectedTotal = filterBySearch(index, terms).length;

      for (const limit of [0, -5, 0.5, Number.NaN, 1, 2, 3, sampleRows.length, Infinity]) {
        const expectedItems = rankBySearch(index, terms, limit);
        expect(
          rankRowsBySearchWithCount(
            sampleRows,
            query,
            (r) => [r.title, r.artist, r.album],
            limit,
            cache
          )
        ).toEqual({
          items: expectedItems,
          totalMatches: expectedTotal
        });
        expect(
          rankRowsBySearchWithCount(
            sampleRows,
            terms,
            (r) => [r.title, r.artist, r.album],
            limit,
            cache
          )
        ).toEqual({
          items: expectedItems,
          totalMatches: expectedTotal
        });
      }
    }
  });
});
