import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import type { InstanceSettingView } from '#lib/api-client.ts';
import {
  changesFor,
  dirtyGroupsFor,
  groupSettings,
  initialDrafts,
  keySourceOf,
  labelOf,
  problemsFor,
  splitErrors,
  unsavedChangesLabel,
  type Draft
} from './instance-settings';

const setting = (over: Partial<InstanceSettingView> & Pick<InstanceSettingView, 'key'>) =>
  ({
    group: 'ai-grading',
    kind: 'text',
    source: 'default',
    hasValue: false,
    hasSavedValue: false,
    value: '',
    defaultValue: '',
    pinnedBy: null,
    ...over
  }) satisfies InstanceSettingView;

const model = setting({
  key: 'QualityGrading:Model',
  source: 'saved',
  hasValue: true,
  hasSavedValue: true,
  value: 'saved/model',
  defaultValue: 'default/model'
});
const url = setting({
  key: 'QualityGrading:BaseUrl',
  kind: 'url',
  hasValue: true,
  value: 'https://default.example/v1',
  defaultValue: 'https://default.example/v1'
});
const key = setting({
  key: 'QualityGrading:ApiKey',
  kind: 'secret',
  source: 'saved',
  hasValue: true,
  hasSavedValue: true,
  value: null,
  defaultValue: null
});
const pinned = setting({
  key: 'Navidrome:BaseUrl',
  group: 'navidrome',
  kind: 'url',
  source: 'environment',
  hasValue: true,
  value: 'http://navidrome:4533',
  pinnedBy: { variable: 'NAVIDROME_URL', configVariable: 'Navidrome__BaseUrl' }
});
const group = [model, url, key];

function edit(edits: Record<string, Partial<Draft>>) {
  const drafts = initialDrafts([...group, pinned]);
  for (const [k, d] of Object.entries(edits)) Object.assign(drafts[k], d);
  return drafts;
}

describe('changesFor', () => {
  it('sends nothing for untouched fields, a saved value included', () => {
    expect(changesFor(group, initialDrafts(group))).toEqual({});
  });

  it('opens a saved field on its value and a default one empty', () => {
    const drafts = initialDrafts(group);
    expect(drafts[model.key].text).toBe('saved/model');
    expect(drafts[url.key].text).toBe('');
    expect(drafts[key.key].text).toBe('');
  });

  it('sends a changed value trimmed, and an emptied saved value as a clear', () => {
    expect(changesFor(group, edit({ [model.key]: { text: '  other/model ' } }))).toEqual({
      [model.key]: 'other/model'
    });
    expect(changesFor(group, edit({ [model.key]: { text: '  ' } }))).toEqual({ [model.key]: null });
  });

  it('replaces a secret with typed text and clears it only when asked', () => {
    expect(changesFor(group, edit({ [key.key]: { text: 'sk-new' } }))).toEqual({
      [key.key]: 'sk-new'
    });
    expect(changesFor(group, edit({ [key.key]: { clear: true } }))).toEqual({ [key.key]: null });
  });

  it('never clears a secret that has nothing saved', () => {
    const unset = { ...key, source: 'default', hasValue: false, hasSavedValue: false } as const;
    const drafts = initialDrafts([unset]);
    drafts[unset.key].clear = true;
    expect(changesFor([unset], drafts)).toEqual({});
    expect(changesFor([unset], drafts, new Set([unset.key]))).toEqual({ [unset.key]: null });
  });

  it('drops a pending removal when another admin repairs a quarantined plain field', () => {
    const drafts = edit({ [model.key]: { text: '', clear: true } });
    expect(changesFor([model], drafts, new Set([model.key]))).toEqual({ [model.key]: null });
    expect(changesFor([model], drafts)).toEqual({});
  });

  it('never sends a field the environment sets', () => {
    expect(changesFor([pinned], edit({ [pinned.key]: { text: 'http://elsewhere' } }))).toEqual({});
  });
});

describe('groupSettings', () => {
  it('orders groups by the page and keeps the server order inside each', () => {
    const groups = groupSettings([pinned, url, model]);
    expect(groups.map((g) => g.id)).toEqual(['ai-grading', 'navidrome']);
    expect(groups[0].settings.map((s) => s.key)).toEqual([url.key, model.key]);
  });

  it('still shows a group this build has no words for', () => {
    const odd = setting({ key: 'New:Thing', group: 'new-group' as never });
    expect(groupSettings([odd]).map((g) => g.title)).toEqual(['new-group']);
  });
});

describe('problems and errors', () => {
  it('finds the problems that touch a group', () => {
    const problems = [
      { keys: [key.key], reason: 'A saved secret can no longer be decrypted.' },
      { keys: ['Navidrome:Password'], reason: 'other' }
    ];
    expect(problemsFor(problems, group)).toEqual([problems[0]]);
  });

  it('puts an error under its field, and one without a field under the group', () => {
    const split = splitErrors(
      [
        { key: url.key, message: 'Must be an absolute http(s) URL.' },
        { key: null, message: 'Navidrome needs a URL, user and password together.' },
        { key: 'Navidrome:Username', message: 'Pinned.' }
      ],
      group
    );
    expect(split.byKey).toEqual({ [url.key]: ['Must be an absolute http(s) URL.'] });
    expect(split.general).toEqual([
      'Navidrome needs a URL, user and password together.',
      'Username: Pinned.'
    ]);
  });
});

describe('dirtyGroupsFor and unsavedChangesLabel', () => {
  const acoustid = setting({
    key: 'MusicEnricher:AcoustIdApiKey',
    group: 'acoustid',
    kind: 'secret',
    source: 'saved',
    hasValue: true,
    hasSavedValue: true,
    value: null,
    defaultValue: null
  });
  const sender = setting({
    key: 'Resend:FromAddress',
    group: 'email',
    kind: 'email',
    source: 'default',
    hasValue: false,
    hasSavedValue: false,
    value: '',
    defaultValue: ''
  });
  const allSettings = [acoustid, sender, ...group, pinned];
  const allGroups = groupSettings(allSettings);

  it('returns no dirty groups when untouched or when only pinned fields are edited', () => {
    const drafts = initialDrafts(allSettings);
    expect(dirtyGroupsFor(allGroups, drafts)).toEqual([]);
    drafts[pinned.key].text = 'http://other';
    expect(dirtyGroupsFor(allGroups, drafts)).toEqual([]);
  });

  it('tracks edited text fields and staged secret removals across multiple groups', () => {
    const drafts = initialDrafts(allSettings);
    drafts[acoustid.key].clear = true;
    drafts[sender.key].text = 'Music <noreply@example.com>';
    drafts[model.key].text = 'other/model';

    expect(dirtyGroupsFor(allGroups, drafts).map((g) => g.id)).toEqual([
      'acoustid',
      'email',
      'ai-grading'
    ]);
  });

  it('formats singular, plural, and multi-group unsaved summaries', () => {
    expect(unsavedChangesLabel(0, 0)).toBe('');
    expect(unsavedChangesLabel(1, 1)).toBe('1 unsaved change');
    expect(unsavedChangesLabel(2, 1)).toBe('2 unsaved changes');
    expect(unsavedChangesLabel(2, 2)).toBe('2 unsaved changes across 2 groups');
    expect(unsavedChangesLabel(3, 2)).toBe('3 unsaved changes across 2 groups');
  });
});

describe('SettingsV2 and InstanceSettingsCard draft preservation wiring', () => {
  const here = import.meta.dirname;
  const cardSrc = readFileSync(resolve(here, 'InstanceSettingsCard.svelte'), 'utf8');
  const settingsSrc = readFileSync(resolve(here, '../v2/SettingsV2.svelte'), 'utf8');

  it('keeps drafts strictly in memory without writing to browser storage', () => {
    expect(cardSrc).not.toMatch(/localStorage|sessionStorage/);
  });

  it('lazy-mounts InstanceSettingsCard in a persistent hidden container and resets scroll', () => {
    expect(settingsSrc).toContain(
      "if (section === 'instance' && canSee('instance')) instanceMounted = true;"
    );
    expect(settingsSrc).toContain("{#if instanceMounted && canSee('instance')}");
    expect(settingsSrc).toContain("class:hidden={section !== 'instance'}");
    expect(settingsSrc).toContain('instanceScrollViewport.scrollTop = 0');
    expect(settingsSrc).toContain("section !== 'providers' && section !== 'instance'");
  });

  it('wires unsaved indicator, sticky save bar, and navigation/unload guards', () => {
    expect(cardSrc).toContain('data-slot="instance-sticky-save-bar"');
    expect(cardSrc).toContain('export function discardAll()');
    expect(cardSrc).toContain('async function saveAll()');
    expect(settingsSrc).toContain('data-slot="unsaved-indicator"');
    expect(settingsSrc).toContain('onbeforeunload={handleBeforeUnload}');
    expect(settingsSrc).toContain('beforeNavigate(');
    expect(settingsSrc).toContain('Unsaved changes');
    expect(settingsSrc).toContain('Keep editing');
    expect(settingsSrc).toContain('Discard changes');
  });

  it('hands focus off from the sticky save bar on Discard and successful Save all', () => {
    expect(cardSrc).toContain(
      "import { captureFocusHandoff, type FocusTargetCandidate } from '#lib/focus-handoff.ts';"
    );
    expect(cardSrc).toContain('bind:this={stickySaveBarEl}');
    expect(cardSrc).toContain('captureFocusHandoff(stickySaveBarEl)');
    expect(cardSrc).toContain(
      'if (!hasChanges) {\n      await handoff.moveAfterTick(settingsAnchorCandidates(pendingIds));'
    );
    expect(cardSrc).toContain('void handoff.moveAfterTick(settingsAnchorCandidates(pendingIds));');
    expect(cardSrc).toContain('headerTabIndex={-1}');
    expect(cardSrc).toContain('blurAfterPointerClick(e);');
  });
});

describe('the lyrics keys', () => {
  it('tells the Whisper key and the Gemini key apart', () => {
    expect(labelOf('LyricsTranscription:ApiKey')).toBe('Whisper API key');
    expect(labelOf('LyricsTranscription:GeminiApiKey')).toBe('Gemini API key');
  });

  it('says where to get a Gemini key, and nothing for a key that depends on the endpoint', () => {
    expect(keySourceOf('LyricsTranscription:GeminiApiKey')?.href).toBe(
      'https://aistudio.google.com/apikey'
    );
    expect(keySourceOf('LyricsTranscription:ApiKey')).toBeUndefined();
  });
});
