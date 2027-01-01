import { render } from 'svelte/server';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { SmartPlaylistRules } from '#lib/api/playlists.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import { ratingPrefs } from '#lib/stores/rating-prefs.svelte.ts';
import {
  MAX_SMART_CONDITIONS,
  prepareAddNodeFocusHandoff,
  prepareNodeRemovalFocusHandoff,
  type SmartBuilderElementLookup
} from './smart-playlist-builder.ts';

vi.mock('#lib/components/ui/bottom-sheet/index.ts', () => {
  const PassThrough = (
    renderer: unknown,
    props?: {
      children?: (r: unknown) => void;
      leading?: (r: unknown) => void;
      trailing?: (r: unknown) => void;
    }
  ) => {
    props?.leading?.(renderer);
    props?.trailing?.(renderer);
    props?.children?.(renderer);
  };
  return {
    Root: PassThrough,
    Action: PassThrough
  };
});

import SmartPlaylistBuilderSheet from './SmartPlaylistBuilderSheet.svelte';

type FakeElementOptions = {
  isConnected?: boolean;
  disabled?: boolean;
};

function fakeElement(options: FakeElementOptions = {}) {
  const el = {
    isConnected: options.isConnected ?? true,
    hidden: false,
    disabled: options.disabled ?? false,
    inert: false,
    focus: vi.fn(),
    getAttribute: () => null,
    hasAttribute: (name: string) => (name === 'disabled' ? Boolean(el.disabled) : false),
    closest: () => null,
    contains: (node: Node | null) => node === (el as unknown as Node)
  };
  return el as unknown as HTMLElement & {
    focus: ReturnType<typeof vi.fn>;
    isConnected: boolean;
    disabled: boolean;
  };
}

function fakeContainer(contained: Set<unknown>) {
  return {
    contains: (node: Node | null) => contained.has(node)
  };
}

function installFakeDocument(activeElement: unknown) {
  const body = fakeElement();
  const doc = {
    activeElement,
    body,
    documentElement: fakeElement()
  };
  vi.stubGlobal('document', doc);
  return doc;
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  liveAnnouncer.reset();
  ratingPrefs.setEnabled(false);
});

describe('SmartPlaylistBuilderSheet rating field', () => {
  const ratingOptions = (rules: SmartPlaylistRules | null) => {
    const { body } = render(SmartPlaylistBuilderSheet, {
      props: { open: true, initialRules: rules, onsubmit: vi.fn() }
    });
    return body.match(/<option value="rating"/g)?.length ?? 0;
  };

  it('offers Rating as a rule field and a sort only with star ratings on', () => {
    expect(ratingOptions(null)).toBe(0);
    ratingPrefs.setEnabled(true);
    expect(ratingOptions(null)).toBe(2);
  });

  it('keeps Rating on a rule that already uses it while star ratings are off', () => {
    expect(
      ratingOptions({
        root: {
          match: 'all',
          rules: [{ type: 'condition', field: 'rating', operator: 'gte', value: 4 }]
        },
        sortBy: 'acquiredAtUtc',
        sortDirection: 'desc'
      })
    ).toBe(1);
  });
});

describe('SmartPlaylistBuilderSheet accessibility markup', () => {
  it('renders nested groups in min-w-0 fieldsets with sr-only legends and Label-in-Name button labels', () => {
    const initialRules: SmartPlaylistRules = {
      root: {
        match: 'all',
        rules: [
          { type: 'condition', field: 'genre', operator: 'contains', value: 'Rock' },
          {
            type: 'group',
            match: 'any',
            rules: [
              { type: 'condition', field: 'artist', operator: 'equals', value: 'Radiohead' },
              {
                type: 'group',
                match: 'all',
                rules: [{ type: 'condition', field: 'year', operator: 'gte', value: 2000 }]
              }
            ]
          }
        ]
      },
      sortBy: 'lastPlayedAtUtc',
      sortDirection: 'desc',
      limit: 50
    };

    const { body } = render(SmartPlaylistBuilderSheet, {
      props: {
        open: true,
        initialName: 'Rock Mix',
        initialRules,
        onsubmit: vi.fn().mockResolvedValue(undefined)
      }
    });

    // Fieldset & sr-only legend structure with min-w-0 to prevent flex overflow
    expect(body).toContain('<fieldset data-smart-group="root"');
    expect(body).toContain('<fieldset data-smart-group="1"');
    expect(body).toContain('<fieldset data-smart-group="1.1"');
    expect(body).toContain('min-w-0');
    expect(body).toContain('<legend class="sr-only">Root rules group</legend>');
    expect(body).toContain('<legend class="sr-only">Group 2</legend>');
    expect(body).toContain('<legend class="sr-only">Group 2.2</legend>');

    // Label in Name: Remove group button aria-label starts with visible "Remove group"
    expect(body).toContain('aria-label="Remove group 2 in Root rules group"');
    expect(body).not.toContain('Remove nested group');

    // Label in Name: Rule and Group add buttons start with their visible text
    expect(body).toContain('aria-label="Rule, add to Root rules group"');
    expect(body).toContain('aria-label="Group, add nested to Root rules group"');
    expect(body).toContain('aria-label="Rule, add to Group 2"');
    expect(body).toContain('aria-label="Group, add nested to Group 2"');

    // Valid inputs omit aria-invalid and aria-describedby
    expect(body).not.toContain('aria-invalid="true"');
    expect(body).not.toContain('aria-describedby=');
  });

  it('links aria-invalid and aria-describedby on invalid rule value and track limit inputs', () => {
    const invalidRules: SmartPlaylistRules = {
      root: {
        match: 'all',
        rules: [
          { type: 'condition', field: 'genre', operator: 'contains', value: '' },
          { type: 'condition', field: 'year', operator: 'gte', value: -1 }
        ]
      },
      sortBy: 'lastPlayedAtUtc',
      sortDirection: 'desc',
      limit: 5000
    };

    const { body } = render(SmartPlaylistBuilderSheet, {
      props: {
        open: true,
        initialName: 'Broken Mix',
        initialRules: invalidRules,
        onsubmit: vi.fn().mockResolvedValue(undefined)
      }
    });

    // Summary error paragraph has a stable id and displays the first error (track limit)
    const summaryMatch = body.match(
      /<p id="([^"]+)"[^>]*>\s*Track limit must be between 1 and 1000\.\s*<\/p>/
    );
    expect(summaryMatch).not.toBeNull();
    const summaryId = summaryMatch![1];

    // Track limit input links to the summary error id
    expect(body).toMatch(
      new RegExp(
        `aria-label="Maximum number of tracks"[^>]*aria-invalid="true"[^>]*aria-describedby="${summaryId}"`
      )
    );

    // Invalid rule inputs have aria-invalid="true" and link to field-scoped sr-only errors
    const genreMatch = body.match(
      /aria-label="Value for Genre rule 1 in Root rules group"[^>]*aria-invalid="true"[^>]*aria-describedby="([^"]+)"/
    );
    expect(genreMatch).not.toBeNull();
    expect(body).toContain(
      `<span id="${genreMatch![1]}" class="sr-only">Enter a value for Genre.</span>`
    );

    const yearMatch = body.match(
      /aria-label="Value for Year rule 2 in Root rules group"[^>]*aria-invalid="true"[^>]*aria-describedby="([^"]+)"/
    );
    expect(yearMatch).not.toBeNull();
    expect(body).toContain(
      `<span id="${yearMatch![1]}" class="sr-only">Enter a whole number for Year.</span>`
    );
  });

  it('links a single invalid rule input directly to the visible validation summary id', () => {
    const singleInvalidRule: SmartPlaylistRules = {
      root: {
        match: 'all',
        rules: [{ type: 'condition', field: 'genre', operator: 'contains', value: '' }]
      },
      sortBy: 'lastPlayedAtUtc',
      sortDirection: 'desc',
      limit: 50
    };

    const { body } = render(SmartPlaylistBuilderSheet, {
      props: {
        open: true,
        initialName: 'Empty Genre',
        initialRules: singleInvalidRule,
        onsubmit: vi.fn().mockResolvedValue(undefined)
      }
    });

    const summaryMatch = body.match(/<p id="([^"]+)"[^>]*>\s*Enter a value for Genre\.\s*<\/p>/);
    expect(summaryMatch).not.toBeNull();
    const summaryId = summaryMatch![1];

    expect(body).toMatch(
      new RegExp(
        `aria-label="Value for Genre rule 1 in Root rules group"[^>]*aria-invalid="true"[^>]*aria-describedby="${summaryId}"`
      )
    );
  });
});

describe('SmartPlaylistBuilderSheet focus handoff', () => {
  it('moves focus to the next remaining sibling, then previous sibling, on node removal', async () => {
    const remove0 = fakeElement();
    const remove1 = fakeElement();
    const remove2 = fakeElement();
    const field0 = fakeElement();
    const field1 = fakeElement();
    const rootMatch = fakeElement();

    const contained = new Set<unknown>([remove0, remove1, remove2, field0, field1, rootMatch]);
    const container = fakeContainer(contained);

    const removeButtons = new Map<string, ReturnType<typeof fakeElement>>([
      ['0', remove0],
      ['1', remove1],
      ['2', remove2]
    ]);
    const fields = new Map<string, ReturnType<typeof fakeElement>>([
      ['0', field0],
      ['1', field1]
    ]);

    const lookup: SmartBuilderElementLookup = {
      getGroupContainer: () => container,
      getGroupMatchSelect: (key) => (key === 'root' ? rootMatch : null),
      getRuleFieldSelect: (key) => fields.get(key) ?? null,
      getRemoveButton: (key) => removeButtons.get(key) ?? null
    };

    // Case 1: Remove middle item (index 1 of 3) -> next sibling shifts into post-index 1
    const doc = installFakeDocument(remove1);
    const middleHandoff = prepareNodeRemovalFocusHandoff(lookup, [], 3, 1);
    remove2.isConnected = false;
    removeButtons.delete('2');
    doc.activeElement = doc.body;

    const focusedMiddle = await middleHandoff.complete();
    expect(focusedMiddle).toBe(remove1);
    expect(remove1.focus).toHaveBeenCalledWith({ preventScroll: true });

    // Case 2: Remove last item (index 2 of 3) -> previous sibling at index 1
    remove2.isConnected = true;
    removeButtons.set('2', remove2);
    remove1.focus.mockClear();
    doc.activeElement = remove2;

    const lastHandoff = prepareNodeRemovalFocusHandoff(lookup, [], 3, 2);
    remove2.isConnected = false;
    removeButtons.delete('2');
    doc.activeElement = doc.body;

    const focusedLast = await lastHandoff.complete();
    expect(focusedLast).toBe(remove1);
    expect(remove1.focus).toHaveBeenCalledWith({ preventScroll: true });
  });

  it('targets the remaining rule field select when dropping from 2 rules to 1 unmounts delete buttons', async () => {
    const remove0 = fakeElement();
    const remove1 = fakeElement();
    const remainingField = fakeElement();
    const rootMatch = fakeElement();

    const container = fakeContainer(
      new Set<unknown>([remove0, remove1, remainingField, rootMatch])
    );
    const doc = installFakeDocument(remove1);

    let removeButtonsMounted = true;
    const lookup: SmartBuilderElementLookup = {
      getGroupContainer: () => container,
      getGroupMatchSelect: (key) => (key === 'root' ? rootMatch : null),
      getRuleFieldSelect: (key) => (key === '0' ? remainingField : null),
      getRemoveButton: (key) =>
        removeButtonsMounted ? (key === '0' ? remove0 : key === '1' ? remove1 : null) : null
    };

    const handoff = prepareNodeRemovalFocusHandoff(lookup, [], 2, 1);
    // Simulate length dropping from 2 to 1: both delete buttons unmount
    removeButtonsMounted = false;
    remove0.isConnected = false;
    remove1.isConnected = false;
    doc.activeElement = doc.body;

    const focused = await handoff.complete();
    expect(focused).toBe(remainingField);
    expect(remainingField.focus).toHaveBeenCalledWith({ preventScroll: true });
  });

  it('falls back to the parent group match select when no sibling control is focusable', async () => {
    const remove0 = fakeElement();
    const parentMatch = fakeElement();
    const container = fakeContainer(new Set<unknown>([remove0, parentMatch]));
    const doc = installFakeDocument(remove0);

    const lookup: SmartBuilderElementLookup = {
      getGroupContainer: () => container,
      getGroupMatchSelect: (key) => (key === '1' ? parentMatch : null),
      getRuleFieldSelect: () => null,
      getRemoveButton: () => null
    };

    const handoff = prepareNodeRemovalFocusHandoff(lookup, [1], 2, 0);
    remove0.isConnected = false;
    doc.activeElement = doc.body;

    const focused = await handoff.complete();
    expect(focused).toBe(parentMatch);
    expect(parentMatch.focus).toHaveBeenCalledWith({ preventScroll: true });
  });

  it('moves focus to the newly added rule or subgroup and announces when MAX_SMART_CONDITIONS disables add buttons', async () => {
    const addRuleBtn = fakeElement();
    const addGroupBtn = fakeElement();
    const newRuleField = fakeElement();
    const newGroupMatch = fakeElement();
    const rootMatch = fakeElement();
    const container = fakeContainer(
      new Set<unknown>([addRuleBtn, addGroupBtn, newRuleField, newGroupMatch, rootMatch])
    );

    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');

    const lookup: SmartBuilderElementLookup = {
      getGroupContainer: () => container,
      getGroupMatchSelect: (key) =>
        key === 'root' ? rootMatch : key === '24' ? newGroupMatch : null,
      getRuleFieldSelect: (key) => (key === '24' ? newRuleField : null),
      getRemoveButton: () => null,
      getAddButton: (_groupKey, kind) => (kind === 'rule' ? addRuleBtn : addGroupBtn)
    };

    // Below limit: does not hijack focus or announce
    const doc = installFakeDocument(addRuleBtn);
    const belowLimit = prepareAddNodeFocusHandoff(lookup, [], 5, 'rule');
    expect(belowLimit.completeIfLimitReached(MAX_SMART_CONDITIONS - 1)).toBeNull();
    expect(announceSpy).not.toHaveBeenCalled();

    // Hitting limit on Add rule: announces and focuses newly added rule field select
    const ruleAtLimit = prepareAddNodeFocusHandoff(lookup, [], 24, 'rule');
    addRuleBtn.disabled = true;
    doc.activeElement = doc.body;

    const focusedRule = await ruleAtLimit.completeIfLimitReached(MAX_SMART_CONDITIONS);
    expect(focusedRule).toBe(newRuleField);
    expect(newRuleField.focus).toHaveBeenCalledWith({ preventScroll: true });
    expect(announceSpy).toHaveBeenCalledWith(
      `Condition limit reached (${MAX_SMART_CONDITIONS} of ${MAX_SMART_CONDITIONS} conditions).`,
      { channel: 'smart-playlist-builder' }
    );

    // Hitting limit on Add group: announces and focuses newly added subgroup match select
    announceSpy.mockClear();
    doc.activeElement = addGroupBtn;
    const groupAtLimit = prepareAddNodeFocusHandoff(lookup, [], 24, 'group');
    addGroupBtn.disabled = true;
    doc.activeElement = doc.body;

    const focusedGroup = await groupAtLimit.completeIfLimitReached(MAX_SMART_CONDITIONS);
    expect(focusedGroup).toBe(newGroupMatch);
    expect(newGroupMatch.focus).toHaveBeenCalledWith({ preventScroll: true });
    expect(announceSpy).toHaveBeenCalledTimes(1);
  });
});
