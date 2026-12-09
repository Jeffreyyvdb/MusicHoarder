import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const here = fileURLToPath(new URL('.', import.meta.url));
const hardwareDir = join(here, '..', '..', 'hardware');

type AstNode = {
  type?: string;
  name?: string;
  attributes?: {
    type?: string;
    name?: string;
    value?: { type?: string; data?: string }[] | true;
  }[];
  [key: string]: unknown;
};

function walkElements(node: unknown, visit: (el: AstNode) => void) {
  if (Array.isArray(node)) {
    for (const child of node) walkElements(child, visit);
    return;
  }
  if (!node || typeof node !== 'object') return;
  const ast = node as AstNode;
  if (ast.type === 'RegularElement' || ast.type === 'Component') visit(ast);
  for (const [key, child] of Object.entries(ast)) {
    if (key === 'metadata' || key === 'parent') continue;
    walkElements(child, visit);
  }
}

function staticAttr(el: AstNode, attrName: string): string | true | undefined {
  const attr = el.attributes?.find((a) => a.type === 'Attribute' && a.name === attrName);
  if (!attr) return undefined;
  if (attr.value === true) return true;
  if (Array.isArray(attr.value) && attr.value.length === 1 && attr.value[0]?.type === 'Text') {
    return attr.value[0].data ?? '';
  }
  return undefined;
}

function hasInteractiveDescendant(el: AstNode): boolean {
  let found = false;
  const check = (desc: AstNode) => {
    if (
      (desc.type === 'RegularElement' && (desc.name === 'button' || desc.name === 'a')) ||
      (desc.type === 'Component' && (desc.name === 'TrackRowMenu' || desc.name === 'Button'))
    ) {
      found = true;
    }
  };
  for (const [key, child] of Object.entries(el)) {
    if (key === 'metadata' || key === 'parent' || key === 'attributes') continue;
    walkElements(child, check);
  }
  return found;
}

describe('desktop row sibling-control accessibility', () => {
  for (const file of ['TrackList.svelte', 'AlbumPage.svelte']) {
    it(`${file} never wraps interactive controls inside role="button"`, () => {
      const source = readFileSync(join(here, file), 'utf8');
      const { fragment } = parse(source, { modern: true });

      const nestedRoleButtons: string[] = [];
      let desktopRowCount = 0;
      let mainButtonCount = 0;

      walkElements(fragment, (el) => {
        if (staticAttr(el, 'role') === 'button' && hasInteractiveDescendant(el)) {
          nestedRoleButtons.push(`<${el.name} role="button">`);
        }
        if (staticAttr(el, 'data-mh-row') !== undefined) {
          desktopRowCount += 1;
          expect(staticAttr(el, 'role')).not.toBe('button');
        }
        if (
          el.type === 'RegularElement' &&
          el.name === 'button' &&
          staticAttr(el, 'data-row-main') !== undefined
        ) {
          mainButtonCount += 1;
        }
      });

      expect(nestedRoleButtons).toEqual([]);
      expect(desktopRowCount).toBeGreaterThanOrEqual(1);
      expect(mainButtonCount).toBeGreaterThanOrEqual(2); // compact + desktop
      expect(source).not.toContain('onRowKeydown');
    });
  }

  it('app-skin.css targets [data-mh-row] and [data-row-main] instead of [role="button"] in track/tray lists', () => {
    const css = readFileSync(join(hardwareDir, 'app-skin.css'), 'utf8').replace(/\s+/g, ' ');
    expect(css).not.toMatch(/\[data-mh-(?:tracks|tray-list)[^\]]*\][^{]*\[role=['"]button['"]\]/);
    expect(css).toContain("[data-mh-tracks='wide'] > [data-mh-row]");
    expect(css).toContain(
      "[data-mh-tracks='wide'] > [data-mh-row]:has([aria-current='true'])::before"
    );
    expect(css).toContain("[data-mh-tray-list] [data-mh-row]:has([aria-current='true'])::before");
    expect(css).toContain('[data-mh-tray-list] [data-row-main]');
  });
});
