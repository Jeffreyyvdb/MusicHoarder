import { readdirSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';

const here = fileURLToPath(new URL('.', import.meta.url));
const frontendSrc = resolve(here, '../..');
const repoRoot = resolve(frontendSrc, '../..');
const previewChecksPath = join(repoRoot, 'perf/src/web/preview-checks.ts');

const DATA_ATTR_RE = /\b(data-mh-[a-z0-9-]+|data-row-main)\b/g;

function extractReferencedDataAttrs(source: string): string[] {
  const attrs = new Set<string>();
  for (const match of source.matchAll(DATA_ATTR_RE)) {
    const attr = match[1];
    if (attr) attrs.add(attr);
  }
  return [...attrs].sort();
}

function collectFrontendDataAttrs(dir: string, out = new Set<string>()): Set<string> {
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const full = join(dir, entry.name);
    if (entry.isDirectory()) {
      collectFrontendDataAttrs(full, out);
      continue;
    }
    if (
      (!entry.name.endsWith('.svelte') && !entry.name.endsWith('.ts')) ||
      entry.name.endsWith('.test.ts') ||
      entry.name.endsWith('.spec.ts')
    ) {
      continue;
    }
    const content = readFileSync(full, 'utf8');
    for (const match of content.matchAll(DATA_ATTR_RE)) {
      const attr = match[1];
      if (attr) out.add(attr);
    }
  }
  return out;
}

describe('preview-checks.ts selector contract', () => {
  const previewSource = readFileSync(previewChecksPath, 'utf8');

  it('only references data-mh-* and data-row-main attributes that exist in frontend/src', () => {
    const referenced = extractReferencedDataAttrs(previewSource);
    expect(referenced.length).toBeGreaterThan(0);

    const defined = collectFrontendDataAttrs(frontendSrc);
    const missing = referenced.filter((attr) => !defined.has(attr));
    expect(missing).toEqual([]);
  });
});
