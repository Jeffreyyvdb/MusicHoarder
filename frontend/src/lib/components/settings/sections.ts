import type { ReadonlyURL } from '$app/state';
import type { InstanceSettingGroup } from '#lib/api-client.ts';
import { isAdmin, isDemo } from '#lib/auth/capabilities.ts';
import type { SessionUser } from '#lib/auth/session-types.ts';
import { offersMusicSources } from '#lib/native/ios-limits.ts';
import { GROUPS as INSTANCE_GROUPS } from '#lib/components/settings/instance-settings.ts';

/**
 * Settings' sections and which one a URL shows.
 *
 * The section lives in the URL (`?tab=`), never in component state: on a phone a section is a
 * page pushed on top of the Settings root, so Back has to be able to take it away again, and
 * `?tab=people|sources|account|updates` are live deep links from elsewhere in the app (the Share
 * dialog, the storage sheet, the account panel, the update banner).
 */
export type SectionId =
  | 'sources'
  | 'account'
  | 'playback'
  | 'preferences'
  | 'downloads'
  | 'providers'
  | 'output'
  | 'instance'
  | 'people'
  | 'whats-new'
  | 'updates'
  | 'diagnostics';

export type Section = { id: SectionId; label: string };

// The order a bare /settings falls back through on a desktop (Sources first, as it always has:
// the Spotify page and the account panel's admin link open /settings to reach the source paths
// and credentials). The lists themselves are laid out by the view, not by this order.
export const SECTIONS: readonly Section[] = [
  { id: 'sources', label: 'Sources' },
  { id: 'account', label: 'Account' },
  { id: 'playback', label: 'Playback' },
  { id: 'preferences', label: 'Preferences' },
  { id: 'downloads', label: 'Downloads' },
  { id: 'providers', label: 'Providers' },
  { id: 'output', label: 'Library output' },
  { id: 'instance', label: 'Keys and integrations' },
  { id: 'people', label: 'People' },
  { id: 'whats-new', label: 'What’s new' },
  { id: 'updates', label: 'Updates' },
  { id: 'diagnostics', label: 'Diagnostics' }
];

// Sections that were retired but may still be bookmarked, and where their content went. Filename
// rules was a page holding one "coming soon" row (a dead end on a phone); that note now sits in
// the Providers footer, so an old link lands there.
const RETIRED: ReadonlyMap<string, SectionId> = new Map([['rules', 'providers']]);

type Audience = Pick<SessionUser, 'role' | 'isAdmin'> | null | undefined;

/** What a member has: their own account, preferences, release notes, and what is stored on their device. */
const MEMBER_SECTIONS: ReadonlySet<SectionId> = new Set([
  'account',
  'playback',
  'preferences',
  'downloads',
  'whats-new'
]);

/** Instance-wide administration: the demo account, which any stranger can open, never sees it. */
const ADMIN_ONLY: ReadonlySet<SectionId> = new Set(['people', 'instance', 'diagnostics']);

/** Where music comes from and how it is fetched: not in the iOS app (`#lib/native/ios-limits`). */
const MUSIC_SOURCE_SECTIONS: ReadonlySet<SectionId> = new Set(['sources', 'providers']);

/**
 * An admin sees every section. The demo sees all but People, Keys and integrations, and
 * Diagnostics (inviting and sharing are administration, and the keys are the instance's
 * credentials; its view of the rest is read-only). A member gets Settings for their own
 * account, playback, personal preferences (scrobbling, keyboard shortcuts, notifications),
 * and public release notes, since every other section is instance configuration. `keepsDownloads`
 * is whether this device can keep music on it: only then is there anything to set under Downloads.
 */
export function visibleSections(user: Audience, keepsDownloads = false): Section[] {
  const sections = SECTIONS.filter(
    (s) =>
      (keepsDownloads || s.id !== 'downloads') &&
      (offersMusicSources() || !MUSIC_SOURCE_SECTIONS.has(s.id))
  );
  if (isAdmin(user)) return sections;
  if (isDemo(user)) return sections.filter((s) => !ADMIN_ONLY.has(s.id));
  return sections.filter((s) => MEMBER_SECTIONS.has(s.id));
}

/**
 * The section a URL asks for: `?tab=`, else a `#hash` naming one (older links, the update
 * banner's `/settings#updates` among them, used a hash). Null when it names nothing.
 */
export function requestedSection(url: ReadonlyURL): string | null {
  const tab = url.searchParams.get('tab');
  if (tab) return tab;
  const hash = url.hash.replace(/^#/, '');
  return SECTIONS.some((s) => s.id === hash) ? hash : null;
}

export type SettingsView = {
  /** The section to show; null shows the root list (stacked admin/demo only). */
  section: SectionId | null;
  /**
   * The person a People URL drills into (`?tab=people&person=<id>`): a detail page pushed over
   * the People list at every width. Null everywhere else.
   */
  person: string | null;
  /** A URL to replace the current one with (an invalid or disallowed section), else null. */
  redirect: string | null;
};

/**
 * What /settings shows, and whether the URL needs correcting.
 *
 * - One visible section (a member): it shows directly at every width, with no root and no URL
 *   write; a URL naming anything else is folded back to plain /settings.
 * - A valid section: shown (with `person` when a People URL names one).
 * - A retired section: the section its content moved to, with the URL corrected to match.
 * - No section: the root list when stacked; beside the pane list, the first section (no URL
 *   write — the pane list highlights it).
 * - An invalid or disallowed section: folded to the root when stacked, to the first section
 *   beside the pane list.
 *
 * `stacked` is a phone, or a window too narrow for two panes (SettingsV2 measures it): the root
 * list with each section pushed over it.
 */
export function resolveSettingsView(
  url: ReadonlyURL,
  user: Audience,
  stacked: boolean,
  keepsDownloads = false
): SettingsView {
  const visible = visibleSections(user, keepsDownloads);
  const asked = requestedSection(url);
  const retired = asked !== null ? RETIRED.get(asked) : undefined;
  const requested = retired ?? asked;
  const valid = visible.find((s) => s.id === requested);
  const view = (section: SectionId | null, redirect: string | null): SettingsView => ({
    section,
    person: section === 'people' && !redirect ? url.searchParams.get('person') || null : null,
    redirect
  });

  if (visible.length === 1) {
    const only = visible[0].id;
    return view(only, requested !== null && requested !== only ? '/settings' : null);
  }
  // A retired section shows where its content went, and the URL is corrected to say so.
  if (valid) return view(valid.id, retired ? sectionHref(valid.id) : null);

  const first = visible[0]?.id ?? null;
  if (requested === null) return view(stacked ? null : first, null);
  return stacked ? view(null, '/settings') : view(first, first ? sectionHref(first) : '/settings');
}

/** The URL of one person's page under People. */
export function personHref(id: string): string {
  return `/settings?tab=people&person=${encodeURIComponent(id)}`;
}

/** The URL of a section (what a row links to and what a desktop selection writes). */
export function sectionHref(id: SectionId): string {
  return `/settings?tab=${id}`;
}

/** The URL of a specific Keys and integrations group (`?tab=instance&group=<group>`). */
export function instanceGroupHref(group: InstanceSettingGroup): string {
  return `/settings?tab=instance&group=${encodeURIComponent(group)}`;
}

export function isSectionId(value: string | null | undefined): value is SectionId {
  return value != null && SECTIONS.some((s) => s.id === value);
}

export function isInstanceSettingGroup(
  value: string | null | undefined
): value is InstanceSettingGroup {
  return value != null && INSTANCE_GROUPS.some((g) => g.id === value);
}

/**
 * Resolves a backend-provided Settings deep-link target (`settingsTab` + optional `settingsGroup`)
 * to a validated Settings URL for admins. Non-admin and demo accounts always receive null so they
 * are never shown links to admin-only configuration forms.
 */
export function settingsTargetHref(
  tab: string | null | undefined,
  group?: string | null,
  user?: Audience
): string | null {
  if (!isSectionId(tab)) return null;
  if (user !== undefined && !isAdmin(user)) return null;
  if (tab === 'instance' && isInstanceSettingGroup(group)) return instanceGroupHref(group);
  return sectionHref(tab);
}

/** Human-readable destination label for a Settings deep link (e.g. "Keys and integrations · AI grading"). */
export function settingsTargetLabel(
  tab: string | null | undefined,
  group?: string | null
): string | null {
  if (!isSectionId(tab)) return null;
  const sectionLabel = SECTIONS.find((s) => s.id === tab)?.label ?? null;
  if (!sectionLabel) return null;
  if (tab === 'instance' && isInstanceSettingGroup(group)) {
    const groupTitle = INSTANCE_GROUPS.find((g) => g.id === group)?.title;
    if (groupTitle) return `${sectionLabel} · ${groupTitle}`;
  }
  return sectionLabel;
}
