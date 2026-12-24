import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import { Button } from '#lib/components/ui/button/index.ts';
import { Input } from '#lib/components/ui/input/index.ts';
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

  it('SwitchRow keeps busy switches focusable with aria-disabled, aria-busy, and role="status" even when disabled is also true', () => {
    for (const disabled of [false, true]) {
      const { body } = render(SwitchRow, {
        props: {
          label: 'Download',
          checked: false,
          busy: true,
          disabled,
          onCheckedChange: () => {}
        }
      });

      expect(body).toContain('role="switch"');
      expect(body).not.toMatch(/\sdisabled(?:=|\s|>)/);
      expect(body).toContain('aria-disabled="true"');
      expect(body).toContain('aria-busy="true"');
      expect(body).toContain('role="status"');
      expect(body).toContain('aria-hidden="true"');
      expect(body).toContain('<span class="sr-only">Saving</span>');
    }

    const source = readSrc('lib/components/settings/SwitchRow.svelte');
    expect(source).toContain('if (busy || disabled) return;');
    expect(source).toContain('disabled={busy ? undefined : disabled}');
    expect(source).toContain("aria-disabled={busy ? 'true' : undefined}");
    expect(source).toContain("aria-busy={busy ? 'true' : undefined}");
  });

  it('Input keeps busy fields focusable with readonly and aria-busy without native disabled', () => {
    for (const disabled of [false, true]) {
      const { body } = render(Input, {
        props: {
          type: 'url',
          busy: true,
          disabled
        }
      });

      expect(body).toContain('<input ');
      expect(body).not.toMatch(/\sdisabled(?:=|\s|>)/);
      expect(body).toContain('readonly');
      expect(body).toContain('aria-busy="true"');
      expect(body).toContain('aria-busy:cursor-not-allowed');
      expect(body).toContain('aria-busy:opacity-50');
    }

    const disabledOnly = render(Input, {
      props: {
        type: 'url',
        disabled: true
      }
    });
    expect(disabledOnly.body).toMatch(/\sdisabled(?:=|\s|>)/);
    expect(disabledOnly.body).not.toContain('aria-busy="true"');
  });
});
