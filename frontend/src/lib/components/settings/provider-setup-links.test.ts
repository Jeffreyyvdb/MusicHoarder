import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';

const HERE = dirname(fileURLToPath(import.meta.url));

describe('ProviderModulesPanel setup link accessibility', () => {
  it('never nests an anchor element inside a <label> element', () => {
    const src = readFileSync(resolve(HERE, 'ProviderModulesPanel.svelte'), 'utf8');
    const labels = [...src.matchAll(/<label\b[\s\S]*?<\/label>/g)];
    expect(labels.length).toBeGreaterThan(0);
    for (const match of labels) {
      expect(match[0]).not.toMatch(/<a\b/);
    }
    expect(src).toContain('href={setup.href}');
  });
});
