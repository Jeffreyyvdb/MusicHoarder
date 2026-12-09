import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AST } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const here = fileURLToPath(new URL('.', import.meta.url));
const srcLib = join(here, '..');

const INTERACTIVE_TAGS = new Set(['a', 'button', 'input', 'select', 'textarea', 'summary']);
const INTERACTIVE_COMPONENTS = new Set(['Button', 'TrackRowMenu']);
const INTERACTIVE_ROLES = new Set([
  'button',
  'link',
  'checkbox',
  'menuitem',
  'option',
  'radio',
  'slider',
  'switch',
  'tab'
]);

type SvelteNode = {
  type: string;
  name?: string;
  attributes?: AST.Attribute[];
  [key: string]: unknown;
};

function staticAttr(node: SvelteNode, attrName: string): string | null {
  if (!Array.isArray(node.attributes)) return null;
  for (const attr of node.attributes) {
    if (attr.type !== 'Attribute' || attr.name !== attrName) continue;
    if (attr.value === true) return '';
    if (Array.isArray(attr.value) && attr.value.length === 1 && attr.value[0]?.type === 'Text') {
      return attr.value[0].data;
    }
    return '<dynamic>';
  }
  return null;
}

function isInteractiveNode(node: SvelteNode): boolean {
  if (node.type === 'RegularElement' && typeof node.name === 'string') {
    if (INTERACTIVE_TAGS.has(node.name)) return true;
    const role = staticAttr(node, 'role');
    if (role !== null && INTERACTIVE_ROLES.has(role)) return true;
  }
  if (
    node.type === 'Component' &&
    typeof node.name === 'string' &&
    INTERACTIVE_COMPONENTS.has(node.name)
  ) {
    return true;
  }
  return false;
}

function describeNode(node: SvelteNode): string {
  const role = staticAttr(node, 'role');
  const tag = node.name ?? node.type;
  return role ? `<${tag} role="${role}">` : `<${tag}>`;
}

function walk(
  node: unknown,
  visit: (n: SvelteNode, ancestors: SvelteNode[]) => void,
  ancestors: SvelteNode[] = []
) {
  if (!node || typeof node !== 'object') return;
  if (Array.isArray(node)) {
    for (const item of node) walk(item, visit, ancestors);
    return;
  }
  const record = node as SvelteNode;
  if (typeof record.type === 'string') {
    visit(record, ancestors);
    const nextAncestors = [...ancestors, record];
    for (const [key, value] of Object.entries(record)) {
      if (key === 'type' || key === 'start' || key === 'end' || key === 'name') continue;
      if (value && typeof value === 'object') walk(value, visit, nextAncestors);
    }
  }
}

function findNestedInteractive(relPath: string): string[] {
  const source = readFileSync(join(srcLib, relPath), 'utf8');
  const ast = parse(source, { modern: true });
  const violations: string[] = [];
  walk(ast.fragment, (node, ancestors) => {
    if (!isInteractiveNode(node)) return;
    const interactiveAncestor = ancestors.find(isInteractiveNode);
    if (interactiveAncestor) {
      violations.push(
        `${relPath}: ${describeNode(node)} nested inside ${describeNode(interactiveAncestor)}`
      );
    }
  });
  return violations;
}

function findRoleButtons(relPath: string): string[] {
  const source = readFileSync(join(srcLib, relPath), 'utf8');
  const ast = parse(source, { modern: true });
  const matches: string[] = [];
  walk(ast.fragment, (node) => {
    if (node.type === 'RegularElement' && staticAttr(node, 'role') === 'button') {
      matches.push(`${relPath}: ${describeNode(node)}`);
    }
  });
  return matches;
}

describe('sibling interactive controls (WCAG 2.2 SC 4.1.2)', () => {
  it('never nests interactive controls in LibraryAlbumsGridV2, TrackList, or AlbumPage', () => {
    expect(findNestedInteractive('components/v2/LibraryAlbumsGridV2.svelte')).toEqual([]);
    expect(findNestedInteractive('components/file-browser/TrackList.svelte')).toEqual([]);
    expect(findNestedInteractive('components/file-browser/AlbumPage.svelte')).toEqual([]);
  });

  it('uses native controls instead of role="button" containers in TrackList and AlbumPage', () => {
    expect(findRoleButtons('components/file-browser/TrackList.svelte')).toEqual([]);
    expect(findRoleButtons('components/file-browser/AlbumPage.svelte')).toEqual([]);
  });

  it('uses [role=listitem] and [data-row-main] in hardware skin CSS instead of [role=button]', () => {
    const css = readFileSync(join(srcLib, 'hardware/app-skin.css'), 'utf8');
    expect(css).not.toContain("[data-mh-tracks='wide'] > [role='button']");
    expect(css).not.toContain("[data-mh-tracks] [role='button']");
    expect(css).not.toContain("[data-mh-tray-list] [role='button']");
    expect(css).toContain("[data-mh-tracks='wide'] > [role='listitem']");
    expect(css).toContain("[data-mh-tray-list] [role='listitem']");
    expect(css).toContain('[data-mh-tray-list] [data-row-main]');
  });
});
