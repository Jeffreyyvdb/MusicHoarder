import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AST } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const here = fileURLToPath(new URL('.', import.meta.url));
const miniPlayerSource = readFileSync(join(here, 'MiniPlayer.svelte'), 'utf8');

type SvelteNode = {
  type: string;
  name?: string;
  attributes?: AST.Attribute[];
  [key: string]: unknown;
};

function walk(node: unknown, visit: (n: SvelteNode) => void) {
  if (!node || typeof node !== 'object') return;
  if (Array.isArray(node)) {
    for (const item of node) walk(item, visit);
    return;
  }
  const record = node as SvelteNode;
  if (typeof record.type === 'string') {
    visit(record);
    for (const [key, value] of Object.entries(record)) {
      if (key === 'type' || key === 'start' || key === 'end' || key === 'name') continue;
      if (value && typeof value === 'object') walk(value, visit);
    }
  }
}

function attrText(node: SvelteNode, attrName: string): string | null {
  if (!Array.isArray(node.attributes)) return null;
  for (const attr of node.attributes) {
    if (attr.type !== 'Attribute' || attr.name !== attrName) continue;
    if (attr.value === true) return '';
    if (Array.isArray(attr.value) && attr.value.length === 1 && attr.value[0]?.type === 'Text') {
      return attr.value[0].data;
    }
    return null;
  }
  return null;
}

function attrHandlerIdentifier(node: SvelteNode, attrName: string): string | null {
  if (!Array.isArray(node.attributes)) return null;
  for (const attr of node.attributes) {
    if (attr.type !== 'Attribute' || attr.name !== attrName) continue;
    if (
      !Array.isArray(attr.value) &&
      attr.value !== true &&
      attr.value.type === 'ExpressionTag' &&
      attr.value.expression.type === 'Identifier'
    ) {
      return attr.value.expression.name;
    }
  }
  return null;
}

function hasBooleanAttr(node: SvelteNode, attrName: string): boolean {
  if (!Array.isArray(node.attributes)) return false;
  return node.attributes.some((attr) => attr.type === 'Attribute' && attr.name === attrName);
}

describe('MiniPlayer Now Playing and Lyrics openers', () => {
  const ast = parse(miniPlayerSource, { modern: true });

  it('wires the desktop Lyrics button to openLyrics and keeps all other openers on openNowPlaying', () => {
    const openers: Array<{ label: string | null; handler: string | null }> = [];

    walk(ast.fragment, (node) => {
      if (
        (node.type === 'RegularElement' || node.type === 'Component') &&
        hasBooleanAttr(node, 'data-mh-np-opener')
      ) {
        openers.push({
          label: attrText(node, 'aria-label'),
          handler: attrHandlerIdentifier(node, 'onclick')
        });
      }
    });

    const lyricsOpeners = openers.filter((o) => o.label === 'Lyrics');
    const otherOpeners = openers.filter((o) => o.label !== 'Lyrics');

    expect(lyricsOpeners).toHaveLength(1);
    expect(lyricsOpeners[0]?.handler).toBe('openLyrics');
    expect(otherOpeners.length).toBeGreaterThanOrEqual(4);
    for (const opener of otherOpeners) {
      expect(opener.handler).toBe('openNowPlaying');
    }
  });

  it('routes openLyrics to songDetail.open with lyrics mode and openNowPlaying without a mode option', () => {
    const body = ast.instance?.content.body ?? [];
    const fnSource = (name: string): string | null => {
      for (const stmt of body) {
        if (stmt.type === 'FunctionDeclaration' && stmt.id?.name === name) {
          const { start, end } = stmt as unknown as { start: number; end: number };
          return miniPlayerSource.slice(start, end);
        }
      }
      return null;
    };

    const openNowPlayingSrc = fnSource('openNowPlaying');
    const openLyricsSrc = fnSource('openLyrics');

    expect(openNowPlayingSrc).toContain('songDetail.open(id)');
    expect(openNowPlayingSrc).not.toContain('lyrics');
    expect(openLyricsSrc).toContain("songDetail.open(id, undefined, { mode: 'lyrics' })");
  });
});
