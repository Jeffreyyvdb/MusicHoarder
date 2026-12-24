import { readdirSync, readFileSync } from 'node:fs';
import { join, relative } from 'node:path';
import { describe, expect, it } from 'vitest';

const SRC = join(import.meta.dirname, '..', '..');

function collectSvelteFiles(dir: string): string[] {
  const results: string[] = [];
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const fullPath = join(dir, entry.name);
    if (entry.isDirectory()) {
      results.push(...collectSvelteFiles(fullPath));
    } else if (entry.isFile() && entry.name.endsWith('.svelte')) {
      results.push(fullPath);
    }
  }
  return results;
}

/** Extracts each `<aside ...>` opening tag, respecting quoted strings and Svelte `{...}` expressions. */
function extractAsideOpeningTags(source: string): string[] {
  const tags: string[] = [];
  const pattern = /<aside(?=[\s>/])/g;
  let match: RegExpExecArray | null;
  while ((match = pattern.exec(source)) !== null) {
    let i = match.index + '<aside'.length;
    let braceDepth = 0;
    let quote: '"' | "'" | null = null;
    while (i < source.length) {
      const ch = source[i];
      if (quote) {
        if (ch === '\\') {
          i += 2;
          continue;
        }
        if (ch === quote) quote = null;
      } else if (ch === '"' || ch === "'") {
        quote = ch;
      } else if (ch === '{') {
        braceDepth++;
      } else if (ch === '}') {
        braceDepth = Math.max(0, braceDepth - 1);
      } else if (ch === '>' && braceDepth === 0) {
        tags.push(source.slice(match.index, i + 1));
        break;
      }
      i++;
    }
  }
  return tags;
}

function hasNonEmptyAriaLabel(openingTag: string): boolean {
  const staticAttr = /\baria-label(?:ledby)?\s*=\s*(?:"([^"]*)"|'([^']*)')/g;
  for (const m of openingTag.matchAll(staticAttr)) {
    const val = (m[1] ?? m[2] ?? '').trim();
    if (val.length > 0) return true;
  }
  const dynamicAttr = /\baria-label(?:ledby)?\s*=\s*\{([^}]+)\}/g;
  for (const m of openingTag.matchAll(dynamicAttr)) {
    const expr = (m[1] ?? '').trim();
    if (expr.length > 0 && expr !== "''" && expr !== '""') return true;
  }
  return false;
}

describe('landmark, skip-link, and heading structure', () => {
  it('every <aside> landmark in frontend/src has a non-empty aria-label or aria-labelledby', () => {
    const svelteFiles = collectSvelteFiles(SRC);
    const asideHits: string[] = [];
    const unlabeled: string[] = [];

    for (const filePath of svelteFiles) {
      const source = readFileSync(filePath, 'utf8');
      const tags = extractAsideOpeningTags(source);
      const relPath = relative(SRC, filePath);
      for (const tag of tags) {
        asideHits.push(relPath);
        if (!hasNonEmptyAriaLabel(tag)) {
          unlabeled.push(`${relPath}: ${tag}`);
        }
      }
    }

    expect(asideHits.length).toBeGreaterThan(0);
    expect(unlabeled).toEqual([]);
  });
});
