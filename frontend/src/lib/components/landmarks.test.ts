import { readdirSync, readFileSync } from 'node:fs';
import { join, relative } from 'node:path';
import { parse } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const SRC = join(import.meta.dirname, '..', '..');

function walk(node: unknown, visit: (node: Record<string, unknown>) => void) {
  if (!node || typeof node !== 'object') return;
  if (Array.isArray(node)) {
    for (const child of node) walk(child, visit);
    return;
  }
  visit(node as Record<string, unknown>);
  for (const value of Object.values(node)) walk(value, visit);
}

function attrNonEmpty(attr: Record<string, unknown>): boolean {
  const value = attr.value;
  if (value === true) return true;
  const parts = Array.isArray(value) ? value : value ? [value] : [];
  return parts.some((part) => {
    if (!part || typeof part !== 'object') return false;
    const chunk = part as {
      type?: string;
      data?: string;
      expression?: { type?: string; value?: unknown };
    };
    if (chunk.type === 'Text') return (chunk.data ?? '').trim().length > 0;
    if (chunk.type === 'ExpressionTag') {
      const expr = chunk.expression;
      if (expr?.type === 'Literal' && (expr.value === '' || expr.value == null)) return false;
      return true;
    }
    return false;
  });
}

describe('landmark, skip-link, and heading structure', () => {
  it('every <aside> landmark in frontend/src has a non-empty aria-label or aria-labelledby', () => {
    const svelteFiles = readdirSync(SRC, { recursive: true })
      .map(String)
      .filter((name) => name.endsWith('.svelte'));
    const asideHits: string[] = [];
    const unlabeled: string[] = [];

    for (const name of svelteFiles) {
      const filePath = join(SRC, name);
      const source = readFileSync(filePath, 'utf8');
      if (!source.includes('<aside')) continue;
      const relPath = relative(SRC, filePath);
      const ast = parse(source, { modern: true });
      walk(ast, (node) => {
        if (node.type !== 'RegularElement' || node.name !== 'aside') return;
        asideHits.push(relPath);
        const attributes = Array.isArray(node.attributes) ? node.attributes : [];
        const labeled = attributes.some((attr) => {
          if (!attr || typeof attr !== 'object') return false;
          const a = attr as Record<string, unknown>;
          return (
            a.type === 'Attribute' &&
            (a.name === 'aria-label' || a.name === 'aria-labelledby') &&
            attrNonEmpty(a)
          );
        });
        if (!labeled) unlabeled.push(relPath);
      });
    }

    expect(asideHits.length).toBeGreaterThan(0);
    expect(unlabeled).toEqual([]);
  });
});
