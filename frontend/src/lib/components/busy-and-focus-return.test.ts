import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import { Button } from '#lib/components/ui/button/index.ts';
import PublicButton from '#lib/components/landing/PublicButton.svelte';
import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
import SwitchRow from '#lib/components/settings/SwitchRow.svelte';

const SRC = join(import.meta.dirname, '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

const labelSnippet = createRawSnippet(() => ({
  render: () => '<span>Action</span>'
}));

describe('shared busy primitives', () => {
  it('Button keeps role="link" and tabindex="0" when busy on an href variant', () => {
    const { body } = render(Button, {
      props: {
        href: '/library',
        busy: true,
        children: labelSnippet
      }
    });

    expect(body).toContain('<a ');
    expect(body).not.toContain('href="/library"');
    expect(body).toContain('role="link"');
    expect(body).toContain('tabindex="0"');
    expect(body).toContain('aria-disabled="true"');
    expect(body).toContain('aria-busy="true"');
  });

  it('Button sets role="link" and tabindex="-1" when disabled without busy on an href variant', () => {
    const { body } = render(Button, {
      props: {
        href: '/library',
        disabled: true,
        children: labelSnippet
      }
    });

    expect(body).toContain('<a ');
    expect(body).not.toContain('href="/library"');
    expect(body).toContain('role="link"');
    expect(body).toContain('tabindex="-1"');
    expect(body).toContain('aria-disabled="true"');
    expect(body).not.toContain('aria-busy="true"');
  });

  it('Button keeps non-link busy buttons focusable without native disabled', () => {
    const { body } = render(Button, {
      props: {
        busy: true,
        children: labelSnippet
      }
    });

    expect(body).toContain('<button ');
    expect(body).not.toMatch(/\sdisabled(?:=|\s|>)/);
    expect(body).toContain('aria-disabled="true"');
    expect(body).toContain('aria-busy="true"');
  });

  it('PublicButton keeps role="link" and tabindex="0" when busy on an href variant', () => {
    const { body } = render(PublicButton, {
      props: {
        href: '/login',
        busy: true,
        children: labelSnippet
      }
    });

    expect(body).toContain('<a ');
    expect(body).not.toContain('href="/login"');
    expect(body).toContain('role="link"');
    expect(body).toContain('tabindex="0"');
    expect(body).toContain('aria-disabled="true"');
    expect(body).toContain('aria-busy="true"');
  });

  it('PublicButton sets role="link" and tabindex="-1" when disabled without busy on an href variant', () => {
    const { body } = render(PublicButton, {
      props: {
        href: '/login',
        disabled: true,
        children: labelSnippet
      }
    });

    expect(body).toContain('<a ');
    expect(body).not.toContain('href="/login"');
    expect(body).toContain('role="link"');
    expect(body).toContain('tabindex="-1"');
    expect(body).toContain('aria-disabled="true"');
    expect(body).not.toContain('aria-busy="true"');
  });

  it('GroupedList.Row keeps role="link" and tabindex="0" on busy anchor rows', () => {
    const { body } = render(GroupedList.Row, {
      props: {
        href: '/settings',
        busy: true,
        label: 'Settings'
      }
    });

    expect(body).toContain('<a ');
    expect(body).not.toContain('href="/settings"');
    expect(body).toContain('role="link"');
    expect(body).toContain('tabindex="0"');
    expect(body).toContain('aria-disabled="true"');
    expect(body).toContain('aria-busy="true"');
  });

  it('GroupedList.Row keeps busy button rows focusable without native disabled', () => {
    const { body } = render(GroupedList.Row, {
      props: {
        onclick: () => {},
        busy: true,
        label: 'Save'
      }
    });

    expect(body).toContain('<button ');
    expect(body).not.toMatch(/\sdisabled(?:=|\s|>)/);
    expect(body).toContain('aria-disabled="true"');
    expect(body).toContain('aria-busy="true"');
  });

  it('SwitchRow keeps busy switches focusable with aria-disabled and aria-busy while blocking toggles', () => {
    const { body } = render(SwitchRow, {
      props: {
        label: 'Download',
        checked: false,
        busy: true,
        disabled: false,
        onCheckedChange: () => {}
      }
    });

    expect(body).toContain('role="switch"');
    expect(body).not.toContain(' disabled=""');
    expect(body).not.toContain(' disabled ');
    expect(body).toContain('aria-disabled="true"');
    expect(body).toContain('aria-busy="true"');

    const source = readSrc('lib/components/settings/SwitchRow.svelte');
    expect(source).toContain('if (busy || disabled) return;');
    expect(source).toContain("aria-disabled={busy && !disabled ? 'true' : undefined}");
    expect(source).toContain("aria-busy={busy ? 'true' : undefined}");
  });
});

describe('caller busy migrations and focus return contracts', () => {
  it('SettingsV2 actionRow forwards disabled and busy separately', () => {
    const source = readSrc('lib/components/v2/SettingsV2.svelte');

    expect(source).toContain('disabled={opts.disabled}');
    expect(source).toContain('busy={opts.busy}');
    expect(source).not.toContain('disabled={opts.disabled || opts.busy}');
  });

  it('login page uses busy on async buttons and guards in-flight form submission', () => {
    const source = readSrc('routes/login/+page.svelte');

    expect(source).toContain('busy={isPasskeyLogin}');
    expect(source).toContain('busy={isSending}');
    expect(source).toContain('busy={isStartingDemo}');
    expect(source).toContain('if (isSending) return;');
    expect(source).not.toContain('disabled={isPasskeyLogin}');
    expect(source).not.toContain('disabled={isSending}');
    expect(source).not.toContain('disabled={isStartingDemo}');
  });

  it('landing CTA buttons use busy instead of disabled', () => {
    for (const file of [
      'lib/components/landing/LandingNav.svelte',
      'lib/components/landing/HeroSection.svelte',
      'lib/components/landing/FinalCtaSection.svelte'
    ]) {
      const source = readSrc(file);
      expect(source).toContain('busy={cta.busy}');
      expect(source).not.toContain('disabled={cta.busy}');
    }
  });

  it('share retry and ShareLinkDetail refresh buttons use busy', () => {
    const sharePage = readSrc('routes/share/[token]/+page.svelte');
    expect(sharePage).toContain('busy={retryingShare}');
    expect(sharePage).not.toContain('disabled={retryingShare}');

    const shareDetail = readSrc('lib/components/shares/ShareLinkDetail.svelte');
    expect(shareDetail).toContain('busy={loading}');
    expect(shareDetail).not.toContain('disabled={loading}');
  });

  it('settings cards migrate pending async buttons, rows, and switches to busy', () => {
    const cookies = readSrc('lib/components/settings/YouTubeCookiesCard.svelte');
    expect(cookies).toContain('busy={checking}');
    expect(cookies).toContain('busy={saving}');
    expect(cookies).toContain('disabled={draft.trim().length === 0}');
    expect(cookies).not.toContain('disabled={checking}');
    expect(cookies).not.toContain('disabled={saving || draft.trim().length === 0}');

    const audit = readSrc('lib/components/settings/MusicVideoAuditCard.svelte');
    expect(audit).toContain('busy={loading}');
    expect(audit).toContain('busy={removing === row.songId}');
    expect(audit).not.toContain('disabled={loading}');
    expect(audit).not.toContain('disabled={removing === row.songId}');

    const people = readSrc('lib/components/settings/PeopleCard.svelte');
    expect(people).toContain('disabled={implied}');
    expect(people).toContain('busy={capabilityBusy[key] ?? false}');
    expect(people).not.toContain('disabled={implied || (capabilityBusy[key] ?? false)}');
    expect(people).toContain('busy={grantBusy === friend.id}');
    expect(people).not.toContain('disabled={grantBusy === friend.id}');
    expect(people).toContain('busy={isCreating}');
    expect(people).toContain('disabled={!inviteEmail.trim()}');
    expect(people).not.toContain('disabled={isCreating || !inviteEmail.trim()}');
    expect(people).toContain('if (isCreating) return;');

    const instanceSettings = readSrc('lib/components/settings/InstanceSettingsCard.svelte');
    expect(instanceSettings).toContain('busy={saving === group.id}');
    expect(instanceSettings).toContain(
      'disabled={!changed || (saving !== null && saving !== group.id)}'
    );
    expect(instanceSettings).not.toContain('disabled={!changed || saving !== null}');
  });

  it('SettingsV2 restores focus to the Name row when the inline editor closes', () => {
    const source = readSrc('lib/components/v2/SettingsV2.svelte');

    expect(source).toContain('let nameRowRef = $state<HTMLElement | null>(null);');
    expect(source).toContain('bind:ref={nameRowRef}');
    expect(source).toContain('busy={isSavingName}');
    expect(source).toContain('tick().then(() => nameRowRef?.focus())');
  });

  it('CatalogArtistPage focuses the first newly revealed release after Show all expands', () => {
    const source = readSrc('lib/components/catalog/CatalogArtistPage.svelte');

    expect(source).toContain("import { tick } from 'svelte';");
    expect(source).toContain('releases[SECTION_PREVIEW]');
    expect(source).toContain('await tick();');
    expect(source).toContain('?.focus();');
    expect(source).toContain('{@render card(release, artist.name, section.title)}');
  });
});
