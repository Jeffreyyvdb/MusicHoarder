import { parse, type AST } from 'svelte/compiler';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import * as Command from './index.ts';
import CommandDialogHarness from './__fixtures__/CommandDialogHarness.svelte';
import CommandHarness from './__fixtures__/CommandHarness.svelte';

function getAttr(element: AST.RegularElement, name: string): string | undefined {
  for (const attr of element.attributes) {
    if (attr.type !== 'Attribute' || attr.name !== name) continue;
    if (attr.value === true) return '';
    if (Array.isArray(attr.value) && attr.value.length === 1 && attr.value[0]?.type === 'Text') {
      return attr.value[0].data;
    }
  }
  return undefined;
}

function findElement(
  nodes: AST.Fragment['nodes'],
  predicate: (el: AST.RegularElement) => boolean
): AST.RegularElement | undefined {
  for (const node of nodes) {
    if (node.type !== 'RegularElement') continue;
    if (predicate(node)) return node;
    const found = findElement(node.fragment.nodes, predicate);
    if (found) return found;
  }
  return undefined;
}

describe('ui/command accessibility primitives', () => {
  it('exports Viewport and CommandViewport', () => {
    expect(Command.Viewport).toBeDefined();
    expect(Command.CommandViewport).toBe(Command.Viewport);
  });

  it('renders CommandPrimitive.Viewport inside Command.List with combobox label and listbox aria-label', () => {
    const { body } = render(CommandHarness, {
      props: {
        label: 'Search tracks, albums, artists, pages, or catalog',
        listLabel: 'Search results'
      }
    });

    expect(body).toContain('data-command-input-label');
    expect(body).toContain('Search tracks, albums, artists, pages, or catalog');
    expect(body).toContain('role="combobox"');
    expect(body).toContain('role="listbox"');
    expect(body).toContain('aria-label="Search results"');
    expect(body).toContain('data-slot="command-viewport"');
    expect(body).toContain('data-command-viewport');
    expect(body).toContain('role="option"');
  });

  it('does not inject a duplicate viewport when Command.List uses a custom child snippet', () => {
    const { body } = render(CommandHarness, {
      props: { useCustomChild: true }
    });

    const viewports = body.match(/data-command-viewport/g) ?? [];
    expect(viewports).toHaveLength(1);
    expect(body).toContain('data-custom-list');
  });

  it('mounts Dialog.Title and Dialog.Description inside the portaled Dialog.Content container', () => {
    const { body } = render(CommandDialogHarness, {
      props: {
        open: true,
        title: 'Quick Search',
        description: 'Jump to tracks, albums, artists, or actions'
      }
    });

    const ast = parse(body, { modern: true });
    const dialogContent = findElement(
      ast.fragment.nodes,
      (el) => getAttr(el, 'data-slot') === 'dialog-content'
    );
    expect(dialogContent).toBeDefined();

    const dialogTitle = findElement(
      dialogContent!.fragment.nodes,
      (el) => getAttr(el, 'data-slot') === 'dialog-title'
    );
    const dialogDescription = findElement(
      dialogContent!.fragment.nodes,
      (el) => getAttr(el, 'data-slot') === 'dialog-description'
    );

    expect(dialogTitle).toBeDefined();
    expect(dialogDescription).toBeDefined();
    expect(body).toContain('Quick Search');
    expect(body).toContain('Jump to tracks, albums, artists, or actions');
  });

  it('preserves bits-ui aria-expanded="true" and hidden label markup by default', () => {
    const { body } = render(CommandHarness, {
      props: {
        label: 'Search tracks, albums, artists, or pages'
      }
    });

    const ast = parse(body, { modern: true });
    const hiddenLabel = findElement(
      ast.fragment.nodes,
      (el) => getAttr(el, 'data-command-input-label') !== undefined
    );
    const input = findElement(
      ast.fragment.nodes,
      (el) => el.name === 'input' && getAttr(el, 'role') === 'combobox'
    );

    expect(hiddenLabel).toBeDefined();
    expect(getAttr(hiddenLabel!, 'id')).toBeTruthy();
    expect(input).toBeDefined();
    expect(getAttr(input!, 'aria-expanded')).toBe('true');
  });

  it('applies caller aria-expanded and aria-labelledby overrides or suppression', () => {
    const suppressed = render(CommandHarness, {
      props: {
        ariaExpanded: false,
        ariaLabelledBy: null
      }
    }).body;
    const suppressedAst = parse(suppressed, { modern: true });
    const suppressedInput = findElement(
      suppressedAst.fragment.nodes,
      (el) => el.name === 'input' && getAttr(el, 'role') === 'combobox'
    );

    expect(suppressedInput).toBeDefined();
    expect(getAttr(suppressedInput!, 'aria-expanded')).toBe('false');
    expect(getAttr(suppressedInput!, 'aria-labelledby')).toBeUndefined();

    const custom = render(CommandHarness, {
      props: {
        ariaExpanded: true,
        ariaLabelledBy: 'external-heading-id'
      }
    }).body;
    const customAst = parse(custom, { modern: true });
    const customInput = findElement(
      customAst.fragment.nodes,
      (el) => el.name === 'input' && getAttr(el, 'role') === 'combobox'
    );

    expect(customInput).toBeDefined();
    expect(getAttr(customInput!, 'aria-expanded')).toBe('true');
    expect(getAttr(customInput!, 'aria-labelledby')).toBe('external-heading-id');
  });
});
