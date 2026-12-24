import { readdirSync, readFileSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { describe, expect, it } from 'vitest';

const SRC = resolve(import.meta.dirname, '../..');
const ENGINE = 'lib/glass/glass-engine.ts';
const LOADER = 'lib/glass/glass.svelte.ts';

const sources = readdirSync(SRC, { recursive: true, encoding: 'utf8' })
  .filter((file) => /\.(?:ts|svelte)$/.test(file) && !file.endsWith('.test.ts'))
  .map((file) => ({
    file: relative(SRC, join(SRC, file)),
    code: readFileSync(join(SRC, file), 'utf8').replace(/\/\*[\s\S]*?\*\/|<!--[\s\S]*?-->/g, '')
  }));

/** Files with an import of `specifier` that is still there once the types are gone. */
function runtimeImports(specifier: string): string[] {
  const statement = new RegExp(
    `(?:\\b(?:import|export)\\s+(?!type\\b)(?:[^'";]*?\\bfrom\\s+)?|\\bimport\\(\\s*)['"][^'"]*${specifier}['"]`
  );
  return sources.filter(({ code }) => statement.test(code)).map(({ file }) => file);
}

// A page downloads what it imports statically, and shared components (a switch, a segmented control,
// the seek bar) are on the public pages too: one static import of the library anywhere among them
// ships the WebGL engine to someone who opened a share link or the login page.
describe('the Glass theme loads its library only when it is on', () => {
  it('imports liquid-glass-svelte at runtime from glass-engine.ts alone', () => {
    expect(runtimeImports('liquid-glass-svelte')).toEqual([ENGINE]);
  });

  it('reaches glass-engine.ts through the dynamic import in glass.svelte.ts alone', () => {
    expect(runtimeImports('/glass-engine(?:\\.ts)?')).toEqual([LOADER]);
    const loader = sources.find(({ file }) => file === LOADER)!.code;
    expect(loader).not.toMatch(/\bfrom\s+['"][^'"]*glass-engine/);
  });
});
