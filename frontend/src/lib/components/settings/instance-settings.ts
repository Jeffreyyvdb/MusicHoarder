import type {
  InstanceSettingError,
  InstanceSettingGroup,
  InstanceSettingView,
  InstanceSettingsProblem
} from '#lib/api-client.ts';

/**
 * The page's model of the instance settings: which group each lands in, what each is called, and
 * which edits a group's Save sends. The server owns the list (InstanceSettingsCatalog.All); a key
 * or group this build has no words for still shows, under its raw name.
 */

type GroupInfo = { id: InstanceSettingGroup; title: string; about: string };

export const GROUPS: readonly GroupInfo[] = [
  {
    id: 'acoustid',
    title: 'AcoustID',
    about: 'Identifies songs by their audio fingerprint. Without a key, songs usually need review.'
  },
  {
    id: 'email',
    title: 'Email',
    about: 'Sign-in links and invites are sent through Resend from this address.'
  },
  {
    id: 'ai-grading',
    title: 'AI grading',
    about: 'An OpenAI-compatible endpoint that grades tags and flags songs for the Inbox.'
  },
  {
    id: 'lyrics',
    title: 'Lyrics',
    about:
      'Transcribes lyrics through a speech-to-text endpoint. With a Gemini API key, songs that have no official lyrics go to Gemini Transcribe first. The alignment and translation models run on the AI grading endpoint and key.'
  },
  {
    id: 'navidrome',
    title: 'Navidrome',
    about:
      'Mirrors likes and playlists to a Navidrome server. The URL, user and password are saved together.'
  },
  {
    id: 'lastfm',
    title: 'Last.fm',
    about:
      'Enables per-user Last.fm scrobbling in Preferences. Create an API account at last.fm/api/account/create.'
  }
];

const LABELS: Readonly<Record<string, string>> = {
  'MusicEnricher:SourceDirectory': 'Source music folder',
  'MusicEnricher:DestinationDirectory': 'Organized library folder',
  'MusicEnricher:DownloadDirectory': 'Download staging folder',
  'MusicEnricher:AcoustIdApiKey': 'API key',
  'Resend:ApiKey': 'Resend API key',
  'Resend:FromAddress': 'Sender address',
  'QualityGrading:ApiKey': 'API key',
  'QualityGrading:BaseUrl': 'Endpoint URL',
  'QualityGrading:Model': 'Model',
  'LyricsTranscription:ApiKey': 'Whisper API key',
  'LyricsTranscription:BaseUrl': 'Endpoint URL',
  'LyricsTranscription:Model': 'Transcription model',
  'LyricsTranscription:LlmModel': 'Alignment model',
  'LyricsTranscription:GeminiApiKey': 'Gemini API key',
  'LyricsTranslation:Model': 'Translation model',
  'Navidrome:BaseUrl': 'Server URL',
  'Navidrome:Username': 'Username',
  'Navidrome:Password': 'Password',
  'LastFm:ApiKey': 'API key',
  'LastFm:ApiSecret': 'Shared secret'
};

export const labelOf = (key: string): string => LABELS[key] ?? key;

/** Where an admin gets a key, for the keys that come from one fixed place. */
export type KeySource = { href: string; label: string; note: string };

const KEY_SOURCES: Readonly<Record<string, KeySource>> = {
  'LyricsTranscription:GeminiApiKey': {
    href: 'https://aistudio.google.com/apikey',
    label: 'Get a key in Google AI Studio',
    note: 'Turn on billing for its project. Google charges for each hour of audio.'
  }
};

export const keySourceOf = (key: string): KeySource | undefined => KEY_SOURCES[key];

export type SettingsGroup = GroupInfo & { settings: InstanceSettingView[] };

/** The groups that have settings, in page order, each in the server's order. */
export function groupSettings(settings: readonly InstanceSettingView[]): SettingsGroup[] {
  const filtered = settings.filter((s) => s.group !== 'paths');
  const known: GroupInfo[] = [...GROUPS];
  for (const s of filtered) {
    if (!known.some((g) => g.id === s.group))
      known.push({ id: s.group, title: s.group, about: '' });
  }
  return known
    .map((g) => ({ ...g, settings: filtered.filter((s) => s.group === g.id) }))
    .filter((g) => g.settings.length > 0);
}

/**
 * What the admin has typed into one field. For a plain field `text` is the whole value (blank
 * goes back to the default); for a secret it is a replacement, and `clear` removes the saved one.
 */
export type Draft = { text: string; clear: boolean };

export const isEditable = (s: InstanceSettingView): boolean => s.source !== 'environment';

/** A plain field opens on its saved value; a default shows as the placeholder, not as text. */
export function initialDraft(s: InstanceSettingView): Draft {
  return { text: s.kind !== 'secret' && s.source === 'saved' ? (s.value ?? '') : '', clear: false };
}

export function initialDrafts(settings: readonly InstanceSettingView[]): Record<string, Draft> {
  return Object.fromEntries(settings.map((s) => [s.key, initialDraft(s)]));
}

export const canRemove = (s: InstanceSettingView, problem: boolean): boolean =>
  problem || (s.kind === 'secret' && s.hasSavedValue);

/** The one edit a field sends, or undefined when it is untouched. Null clears. */
function editOf(
  s: InstanceSettingView,
  draft: Draft | undefined,
  problem: boolean
): string | null | undefined {
  if (!draft || !isEditable(s)) return undefined;
  const text = draft.text.trim();
  if (draft.clear) return canRemove(s, problem) ? null : undefined;
  if (s.kind === 'secret') {
    if (text) return text;
    return undefined;
  }
  if (text === initialDraft(s).text.trim()) return undefined;
  return text || null;
}

/** The PUT body's `values` for one group: only the fields the admin changed. */
export function changesFor(
  settings: readonly InstanceSettingView[],
  drafts: Readonly<Record<string, Draft>>,
  problemKeys: ReadonlySet<string> = new Set()
): Record<string, string | null> {
  const values: Record<string, string | null> = {};
  for (const s of settings) {
    const edit = editOf(s, drafts[s.key], problemKeys.has(s.key));
    if (edit !== undefined) values[s.key] = edit;
  }
  return values;
}

/** Groups that have at least one unsaved edit or staged removal. */
export function dirtyGroupsFor(
  groups: readonly SettingsGroup[],
  drafts: Readonly<Record<string, Draft>>,
  problemKeys: ReadonlySet<string> = new Set()
): SettingsGroup[] {
  return groups.filter((g) => Object.keys(changesFor(g.settings, drafts, problemKeys)).length > 0);
}

/** Human-readable summary for the sticky save bar. */
export function unsavedChangesLabel(changeCount: number, groupCount: number): string {
  if (changeCount <= 0) return '';
  const changeWord = changeCount === 1 ? 'change' : 'changes';
  if (groupCount > 1) return `${changeCount} unsaved ${changeWord} across ${groupCount} groups`;
  return `${changeCount} unsaved ${changeWord}`;
}

/** Saved values the server ignores that touch any of these settings. */
export function problemsFor(
  problems: readonly InstanceSettingsProblem[],
  settings: readonly InstanceSettingView[]
): InstanceSettingsProblem[] {
  return problems.filter((p) => p.keys.some((k) => settings.some((s) => s.key === k)));
}

/**
 * A refusal split between the fields it names and the group: an error for a key outside this
 * group (or none) is said once, under the group.
 */
export function splitErrors(
  errors: readonly InstanceSettingError[],
  settings: readonly InstanceSettingView[]
): { byKey: Record<string, string[]>; general: string[] } {
  const byKey: Record<string, string[]> = {};
  const general: string[] = [];
  for (const e of errors) {
    if (e.key && settings.some((s) => s.key === e.key)) (byKey[e.key] ??= []).push(e.message);
    else general.push(e.key ? `${labelOf(e.key)}: ${e.message}` : e.message);
  }
  return { byKey, general };
}
