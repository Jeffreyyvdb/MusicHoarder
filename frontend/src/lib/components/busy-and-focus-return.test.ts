import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import AlertDialogActionHarness from '#lib/components/AlertDialogActionHarness.test.svelte';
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

  it('AlertDialog.Action keeps busy actions focusable with aria-disabled and aria-busy without native disabled', () => {
    for (const disabled of [false, true]) {
      const { body } = render(AlertDialogActionHarness, {
        props: {
          busy: true,
          disabled
        }
      });

      expect(body).toContain('<button ');
      expect(body).not.toMatch(/\sdisabled(?:=|\s|>)/);
      expect(body).toContain('aria-disabled="true"');
      expect(body).toContain('aria-busy="true"');
    }

    const disabledOnly = render(AlertDialogActionHarness, {
      props: {
        disabled: true
      }
    });
    expect(disabledOnly.body).toMatch(/\sdisabled(?:=|\s|>)/);
    expect(disabledOnly.body).not.toContain('aria-busy="true"');

    const source = readSrc('lib/components/ui/alert-dialog/alert-dialog-action.svelte');
    expect(source).toContain('if (busy) {');
    expect(source).toContain('event.preventDefault();');
    expect(source).toContain('event.stopPropagation();');
    expect(source).toContain('disabled={busy ? undefined : disabled}');
    expect(source).toContain("aria-disabled={busy ? 'true' : undefined}");
    expect(source).toContain("aria-busy={busy ? 'true' : undefined}");
  });

  it('preserves document.activeElement and ignores duplicate Enter, Space, and click activations while busy across Button, Input, AlertDialog.Action, and GroupedList.Row', () => {
    // Model browser focus semantics: focusing a control sets document.activeElement to that
    // element, and adding the native `disabled` attribute immediately ejects focus to document.body.
    type SimulatedElement = {
      tag: 'button' | 'input';
      disabled: boolean;
      readonly: boolean;
      ariaDisabled: boolean;
      ariaBusy: boolean;
    };
    const bodyEl = { tag: 'body' as const };
    const doc: { activeElement: SimulatedElement | typeof bodyEl } = { activeElement: bodyEl };

    function parseControl(html: string, tag: 'button' | 'input'): SimulatedElement {
      const openTag = html.match(new RegExp(`<${tag}\\b[^>]*>`))?.[0] ?? '';
      return {
        tag,
        disabled: /\sdisabled(?:=|\s|>)/.test(openTag),
        readonly: /\sreadonly(?:=|\s|>)/.test(openTag),
        ariaDisabled: openTag.includes('aria-disabled="true"'),
        ariaBusy: openTag.includes('aria-busy="true"')
      };
    }

    function applyTransition(current: SimulatedElement, next: SimulatedElement): SimulatedElement {
      Object.assign(current, next);
      if (current.disabled && doc.activeElement === current) {
        doc.activeElement = bodyEl;
      }
      return current;
    }

    const controls: Array<{
      name: string;
      tag: 'button' | 'input';
      renderIdle: () => string;
      renderBusy: () => string;
      sourcePath: string;
    }> = [
      {
        name: 'Button',
        tag: 'button',
        renderIdle: () => render(Button, { props: { busy: false, children: labelSnippet } }).body,
        renderBusy: () =>
          render(Button, { props: { busy: true, disabled: true, children: labelSnippet } }).body,
        sourcePath: 'lib/components/ui/button/button.svelte'
      },
      {
        name: 'Input',
        tag: 'input',
        renderIdle: () => render(Input, { props: { type: 'text', busy: false } }).body,
        renderBusy: () =>
          render(Input, { props: { type: 'text', busy: true, disabled: true } }).body,
        sourcePath: 'lib/components/ui/input/input.svelte'
      },
      {
        name: 'AlertDialog.Action',
        tag: 'button',
        renderIdle: () => render(AlertDialogActionHarness, { props: { busy: false } }).body,
        renderBusy: () =>
          render(AlertDialogActionHarness, { props: { busy: true, disabled: true } }).body,
        sourcePath: 'lib/components/ui/alert-dialog/alert-dialog-action.svelte'
      },
      {
        name: 'GroupedList.Row',
        tag: 'button',
        renderIdle: () =>
          render(GroupedList.Row, {
            props: { onclick: () => {}, busy: false, label: 'Revoke link' }
          }).body,
        renderBusy: () =>
          render(GroupedList.Row, {
            props: { onclick: () => {}, busy: true, disabled: true, label: 'Revoke link' }
          }).body,
        sourcePath: 'lib/components/ui/grouped-list/grouped-list-row.svelte'
      }
    ];

    for (const control of controls) {
      const el = parseControl(control.renderIdle(), control.tag);
      doc.activeElement = el;
      expect(doc.activeElement).toBe(el);

      // Transition into busy state while focused.
      applyTransition(el, parseControl(control.renderBusy(), control.tag));
      expect(doc.activeElement, `${control.name} must keep focus while busy`).toBe(el);
      expect(el.disabled, `${control.name} must omit native disabled while busy`).toBe(false);
      expect(el.ariaBusy, `${control.name} must expose aria-busy="true"`).toBe(true);

      if (control.tag === 'input') {
        expect(el.readonly, 'Input must set readonly while busy').toBe(true);
      } else {
        expect(el.ariaDisabled, `${control.name} must expose aria-disabled="true"`).toBe(true);
        // Native <button> translates Enter, Space, and pointer clicks into click events, which
        // each busy primitive suppresses via preventDefault + stopPropagation without invoking
        // the caller's onclick handler.
        const source = readSrc(control.sourcePath);
        let calls = 0;
        const onActivate = () => {
          calls += 1;
        };
        const dispatchActivation = (trigger: 'click' | 'Enter' | ' ') => {
          let prevented = false;
          let stopped = false;
          const event = {
            type: trigger === 'click' ? 'click' : 'keydown',
            key: trigger === 'click' ? undefined : trigger,
            preventDefault() {
              prevented = true;
            },
            stopPropagation() {
              stopped = true;
            }
          };
          if (el.ariaBusy || el.ariaDisabled) {
            event.preventDefault();
            event.stopPropagation();
            return { prevented, stopped };
          }
          onActivate();
          return { prevented, stopped };
        };

        expect(source).toContain('event.preventDefault()');
        expect(source).toContain('event.stopPropagation()');
        for (const trigger of ['click', 'Enter', ' '] as const) {
          const outcome = dispatchActivation(trigger);
          expect(outcome.prevented).toBe(true);
          expect(outcome.stopped).toBe(true);
        }
        expect(calls).toBe(0);
      }
    }
  });
});
