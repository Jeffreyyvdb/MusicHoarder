import { describe, expect, it } from 'vitest';
import {
  instanceGroupHref,
  personHref,
  requestedSection,
  resolveSettingsView,
  sectionHref,
  settingsTargetHref,
  settingsTargetLabel,
  visibleSections
} from './sections';

const admin = { role: 'Admin', isAdmin: true } as const;
const demo = { role: 'Demo', isAdmin: false } as const;
const member = { role: 'Member', isAdmin: false } as const;

const at = (path: string) => new URL(path, 'http://x');

describe('visibleSections', () => {
  it('gives an admin all eleven, the demo all but the admin-only three, a member Account, Playback, Preferences, and What’s new', () => {
    expect(visibleSections(admin).map((s) => s.id)).toEqual([
      'sources',
      'account',
      'playback',
      'preferences',
      'providers',
      'output',
      'instance',
      'people',
      'whats-new',
      'updates',
      'diagnostics'
    ]);
    expect(visibleSections(demo).map((s) => s.id)).toEqual([
      'sources',
      'account',
      'playback',
      'preferences',
      'providers',
      'output',
      'whats-new',
      'updates'
    ]);
    expect(visibleSections(member).map((s) => s.id)).toEqual([
      'account',
      'playback',
      'preferences',
      'whats-new'
    ]);
  });

  it('adds Downloads for everyone, and only on a device that keeps music', () => {
    for (const user of [admin, demo, member]) {
      expect(visibleSections(user).some((s) => s.id === 'downloads')).toBe(false);
      expect(visibleSections(user, true).some((s) => s.id === 'downloads')).toBe(true);
    }
    const url = at('/settings?tab=downloads');
    expect(resolveSettingsView(url, member, true, true).section).toBe('downloads');
    expect(resolveSettingsView(url, member, true).redirect).toBe('/settings');
  });
});

describe('requestedSection', () => {
  it('reads ?tab=, then a #hash naming a section', () => {
    expect(requestedSection(at('/settings?tab=people'))).toBe('people');
    expect(requestedSection(at('/settings#updates'))).toBe('updates');
    expect(requestedSection(at('/settings?tab=account#updates'))).toBe('account');
    expect(requestedSection(at('/settings#top'))).toBeNull();
    expect(requestedSection(at('/settings'))).toBeNull();
  });
});

describe('resolveSettingsView', () => {
  it('shows the root on a phone and the first section on a desktop for a bare /settings', () => {
    expect(resolveSettingsView(at('/settings'), admin, true)).toEqual({
      section: null,
      person: null,
      redirect: null
    });
    expect(resolveSettingsView(at('/settings'), admin, false)).toEqual({
      section: 'sources',
      person: null,
      redirect: null
    });
    expect(resolveSettingsView(at('/settings'), demo, true).section).toBeNull();
  });

  it('honours the live deep links at both widths', () => {
    for (const tab of [
      'people',
      'sources',
      'account',
      'preferences',
      'whats-new',
      'updates'
    ] as const) {
      for (const compact of [true, false]) {
        expect(resolveSettingsView(at(`/settings?tab=${tab}`), admin, compact)).toEqual({
          section: tab,
          person: null,
          redirect: null
        });
      }
    }
    expect(resolveSettingsView(at('/settings#updates'), admin, true).section).toBe('updates');
  });

  it('folds an invalid or disallowed section to the root (phone) or the first section (desktop)', () => {
    expect(resolveSettingsView(at('/settings?tab=nope'), admin, true)).toEqual({
      section: null,
      person: null,
      redirect: '/settings'
    });
    expect(resolveSettingsView(at('/settings?tab=nope'), admin, false)).toEqual({
      section: 'sources',
      person: null,
      redirect: '/settings?tab=sources'
    });
    // Not an own key: a prototype name must not read as a retired section.
    expect(resolveSettingsView(at('/settings?tab=constructor'), admin, true).redirect).toBe(
      '/settings'
    );
    // People is administration: the demo is folded away from it, person and all.
    expect(resolveSettingsView(at('/settings?tab=people&person=7'), demo, false)).toEqual({
      section: 'sources',
      person: null,
      redirect: '/settings?tab=sources'
    });
    // So are the instance's keys and diagnostics: a demo link to them lands on the root or the first section.
    expect(resolveSettingsView(at('/settings?tab=instance'), demo, true)).toEqual({
      section: null,
      person: null,
      redirect: '/settings'
    });
    expect(resolveSettingsView(at('/settings?tab=instance'), admin, true).section).toBe('instance');
    expect(resolveSettingsView(at('/settings?tab=diagnostics'), demo, false)).toEqual({
      section: 'sources',
      person: null,
      redirect: '/settings?tab=sources'
    });
    expect(resolveSettingsView(at('/settings?tab=diagnostics'), admin, false).section).toBe(
      'diagnostics'
    );
  });

  it('sends the retired Filename rules link to Providers, where its note now lives', () => {
    for (const compact of [true, false]) {
      expect(resolveSettingsView(at('/settings?tab=rules'), admin, compact)).toEqual({
        section: 'providers',
        person: null,
        redirect: '/settings?tab=providers'
      });
    }
    expect(resolveSettingsView(at('/settings?tab=rules'), demo, true).section).toBe('providers');
    expect(resolveSettingsView(at('/settings?tab=rules'), member, true)).toEqual({
      section: null,
      person: null,
      redirect: '/settings'
    });
    expect(resolveSettingsView(at('/settings?tab=rules'), member, false)).toEqual({
      section: 'account',
      person: null,
      redirect: '/settings?tab=account'
    });
  });

  it('drills into one person under People, and only there', () => {
    const id = 'a1b2 c3';
    expect(personHref(id)).toBe('/settings?tab=people&person=a1b2%20c3');
    for (const compact of [true, false]) {
      expect(resolveSettingsView(at(personHref(id)), admin, compact)).toEqual({
        section: 'people',
        person: id,
        redirect: null
      });
    }
    expect(resolveSettingsView(at('/settings?tab=people&person='), admin, true).person).toBeNull();
    expect(
      resolveSettingsView(at('/settings?tab=account&person=7'), admin, true).person
    ).toBeNull();
  });

  it('shows a member Account, Playback, Preferences, and What’s new, with root on phone and Account on desktop', () => {
    expect(resolveSettingsView(at('/settings'), member, true)).toEqual({
      section: null,
      person: null,
      redirect: null
    });
    expect(resolveSettingsView(at('/settings'), member, false)).toEqual({
      section: 'account',
      person: null,
      redirect: null
    });
    for (const compact of [true, false]) {
      for (const tab of ['account', 'playback', 'preferences', 'whats-new'] as const) {
        expect(resolveSettingsView(at(`/settings?tab=${tab}`), member, compact)).toEqual({
          section: tab,
          person: null,
          redirect: null
        });
      }
    }
    expect(resolveSettingsView(at('/settings?tab=people'), member, true)).toEqual({
      section: null,
      person: null,
      redirect: '/settings'
    });
    expect(resolveSettingsView(at('/settings?tab=people'), member, false)).toEqual({
      section: 'account',
      person: null,
      redirect: '/settings?tab=account'
    });
  });

  it('resolves typed deep links for sources and instance groups at both widths', () => {
    expect(sectionHref('sources')).toBe('/settings?tab=sources');
    expect(instanceGroupHref('ai-grading')).toBe('/settings?tab=instance&group=ai-grading');

    for (const compact of [true, false]) {
      expect(resolveSettingsView(at(sectionHref('sources')), admin, compact)).toEqual({
        section: 'sources',
        person: null,
        redirect: null
      });
      expect(resolveSettingsView(at(instanceGroupHref('ai-grading')), admin, compact)).toEqual({
        section: 'instance',
        person: null,
        redirect: null
      });
    }

    // Demo and member accounts are redirected away from admin-only instance deep links.
    expect(resolveSettingsView(at(instanceGroupHref('ai-grading')), demo, true)).toEqual({
      section: null,
      person: null,
      redirect: '/settings'
    });
    expect(resolveSettingsView(at(instanceGroupHref('ai-grading')), demo, false)).toEqual({
      section: 'sources',
      person: null,
      redirect: '/settings?tab=sources'
    });
    expect(resolveSettingsView(at(instanceGroupHref('ai-grading')), member, true)).toEqual({
      section: null,
      person: null,
      redirect: '/settings'
    });
    expect(resolveSettingsView(at(instanceGroupHref('ai-grading')), member, false)).toEqual({
      section: 'account',
      person: null,
      redirect: '/settings?tab=account'
    });
  });
});

describe('settingsTargetHref and settingsTargetLabel', () => {
  it('builds typed Settings deep links for admins and hides them from demo and member accounts', () => {
    expect(settingsTargetHref('instance', 'ai-grading', admin)).toBe(
      '/settings?tab=instance&group=ai-grading'
    );
    expect(settingsTargetHref('instance', 'acoustid', admin)).toBe(
      '/settings?tab=instance&group=acoustid'
    );
    expect(settingsTargetHref('sources', null, admin)).toBe('/settings?tab=sources');
    expect(settingsTargetHref('instance', 'unknown-group', admin)).toBe('/settings?tab=instance');
    expect(settingsTargetHref('nope', null, admin)).toBeNull();
    expect(settingsTargetHref(null, null, admin)).toBeNull();

    // Non-admin and demo accounts never receive setup links.
    expect(settingsTargetHref('instance', 'ai-grading', demo)).toBeNull();
    expect(settingsTargetHref('sources', null, demo)).toBeNull();
    expect(settingsTargetHref('instance', 'ai-grading', member)).toBeNull();
    expect(settingsTargetHref('sources', null, member)).toBeNull();
  });

  it('formats human-readable destination labels for tabs and instance groups', () => {
    expect(settingsTargetLabel('instance', 'ai-grading')).toBe(
      'Keys and integrations · AI grading'
    );
    expect(settingsTargetLabel('instance', 'navidrome')).toBe('Keys and integrations · Navidrome');
    expect(settingsTargetLabel('sources', null)).toBe('Sources');
    expect(settingsTargetLabel('nope', null)).toBeNull();
  });
});
