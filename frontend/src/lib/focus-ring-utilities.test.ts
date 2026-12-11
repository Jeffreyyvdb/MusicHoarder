import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AtRule, type Container, type Rule } from 'postcss';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import PublicButton from './components/landing/PublicButton.svelte';
import Badge from './components/ui/badge/badge.svelte';
import Button from './components/ui/button/button.svelte';
import ScrollArea from './components/ui/scroll-area/scroll-area.svelte';
import Toggle from './components/ui/toggle/toggle.svelte';
import { cn } from './utils.ts';

const here = dirname(fileURLToPath(import.meta.url));
const appCssPath = resolve(here, '../app.css');
const appCss = readFileSync(appCssPath, 'utf8');

function hexToRgb(hex: string): [number, number, number] {
  const clean = hex.trim().replace(/^#/, '');
  if (!/^[0-9a-fA-F]{6}$/.test(clean)) {
    throw new Error(`Expected 6-digit hex color, got "${hex}"`);
  }
  return [
    parseInt(clean.slice(0, 2), 16),
    parseInt(clean.slice(2, 4), 16),
    parseInt(clean.slice(4, 6), 16)
  ];
}

function relativeLuminance(hex: string): number {
  const [r, g, b] = hexToRgb(hex).map((c) => {
    const s = c / 255;
    return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrastRatio(hexA: string, hexB: string): number {
  const l1 = relativeLuminance(hexA);
  const l2 = relativeLuminance(hexB);
  const lighter = Math.max(l1, l2);
  const darker = Math.min(l1, l2);
  return (lighter + 0.05) / (darker + 0.05);
}

function collectFocusTokensAndUtilities(root: Container) {
  const light: Record<string, string> = {};
  const dark: Record<string, string> = {};
  const lightHighContrast: Record<string, string> = {};
  const darkHighContrast: Record<string, string> = {};
  const nowPlaying: Record<string, string> = {};
  const theme: Record<string, string> = {};
  const utilities: Record<string, string> = {};

  const recordRule = (rule: Rule, target: Record<string, string>) => {
    rule.walkDecls(/^--/, (decl) => {
      target[decl.prop] = decl.value.trim();
    });
  };

  root.each((node) => {
    if (node.type === 'rule') {
      if (node.selector === ':root') recordRule(node, light);
      if (node.selector === '.dark') recordRule(node, dark);
      if (node.selector === '.dark.mh-np') recordRule(node, nowPlaying);
    } else if (node.type === 'atrule') {
      const atRule = node as AtRule;
      if (atRule.name === 'theme') {
        atRule.walkDecls(/^--/, (decl) => {
          theme[decl.prop] = decl.value.trim();
        });
      } else if (atRule.name === 'utility') {
        utilities[atRule.params.trim()] = atRule.toString();
      } else if (atRule.name === 'media' && atRule.params.includes('prefers-contrast: more')) {
        atRule.each((child) => {
          if (child.type === 'rule' && child.selector === ':root') {
            recordRule(child, lightHighContrast);
          } else if (child.type === 'rule' && child.selector === '.dark') {
            recordRule(child, darkHighContrast);
          }
        });
      }
    }
  });

  return {
    light,
    dark,
    lightHighContrast: { ...light, ...lightHighContrast },
    darkHighContrast: { ...dark, ...darkHighContrast },
    nowPlaying: { ...dark, ...nowPlaying },
    theme,
    utilities
  };
}

const parsed = collectFocusTokensAndUtilities(parse(appCss));

describe('shared focus-ring utilities and --ring-destructive tokens', () => {
  it('registers --color-ring-destructive in @theme inline', () => {
    expect(parsed.theme['--color-ring-destructive']).toBe('var(--ring-destructive)');
  });

  it('defines @utility focus-ring, focus-ring-inset, and focus-ring-destructive using native outline', () => {
    expect(parsed.utilities['focus-ring']).toContain('outline: 2px solid var(--ring)');
    expect(parsed.utilities['focus-ring']).toContain('outline-offset: 2px');

    expect(parsed.utilities['focus-ring-inset']).toContain('outline: 2px solid var(--ring)');
    expect(parsed.utilities['focus-ring-inset']).toContain('outline-offset: -2px');
    expect(parsed.utilities['focus-ring-inset']).toContain('box-shadow: inset');

    expect(parsed.utilities['focus-ring-destructive']).toContain(
      'outline: 2px solid var(--ring-destructive)'
    );
    expect(parsed.utilities['focus-ring-destructive']).toContain('outline-offset: 2px');
  });

  it.each([
    ['light', parsed.light, ['#ffffff', '#f2f2f7']],
    ['dark', parsed.dark, ['#000000', '#1c1c1e', '#2c2c2e']],
    ['light prefers-contrast: more', parsed.lightHighContrast, ['#ffffff', '#f2f2f7']],
    ['dark prefers-contrast: more', parsed.darkHighContrast, ['#000000', '#1c1c1e', '#2c2c2e']],
    ['Now Playing (.dark.mh-np)', parsed.nowPlaying, ['#000000', '#464646']]
  ])(
    'clears 3.0:1 non-text contrast for --ring and --ring-destructive in %s mode',
    (_label, themeTokens, surfaces) => {
      const ring = themeTokens['--ring'];
      const ringDestructive = themeTokens['--ring-destructive'];
      expect(ring).toBeDefined();
      expect(ringDestructive).toBeDefined();

      for (const surface of surfaces) {
        expect(contrastRatio(ring, surface)).toBeGreaterThanOrEqual(3.0);
        expect(contrastRatio(ringDestructive, surface)).toBeGreaterThanOrEqual(3.0);
      }
    }
  );

  it('meets exact contrast targets for dark elevated dialogs and Now Playing Sync pill', () => {
    // Dark --ring-destructive (#ff6961) on #2c2c2e elevated dialogs >= 4.94:1.
    expect(contrastRatio(parsed.dark['--ring-destructive'], '#2c2c2e')).toBeGreaterThanOrEqual(
      4.94
    );
    // Now Playing --ring (#ffffff) on max dimmed backdrop (~70/255 = #464646) >= 9.4:1.
    expect(contrastRatio(parsed.nowPlaying['--ring'], '#464646')).toBeGreaterThanOrEqual(9.4);
  });

  it('resolves focus-ring utility conflicts cleanly in cn()', () => {
    expect(cn('focus-ring', 'focus-ring-destructive')).toBe('focus-ring-destructive');
    expect(cn('focus-ring', 'focus-ring-inset')).toBe('focus-ring-inset');
  });
});

describe('shared UI primitives emit opaque focus-ring utilities', () => {
  it('Button emits focus-ring on default and focus-ring-destructive on destructive without translucent rings', () => {
    const defaultHtml = render(Button, { props: { variant: 'default' } }).body;
    expect(defaultHtml).toContain('focus-ring');
    expect(defaultHtml).not.toContain('focus-visible:ring-ring/50');
    expect(defaultHtml).not.toContain('focus-visible:outline-hidden');

    const destructiveHtml = render(Button, { props: { variant: 'destructive' } }).body;
    expect(destructiveHtml).toContain('focus-ring-destructive');
    expect(destructiveHtml).not.toContain('focus-visible:ring-destructive/20');
    expect(destructiveHtml).not.toContain('focus-visible:ring-destructive/40');
    expect(destructiveHtml).not.toContain('focus-visible:ring-ring/50');
    expect(destructiveHtml).not.toContain('focus-visible:outline-hidden');
  });

  it('PublicButton emits focus-ring without translucent rings', () => {
    for (const variant of ['default', 'ghost', 'tinted'] as const) {
      const html = render(PublicButton, { props: { variant } }).body;
      expect(html).toContain('focus-ring');
      expect(html).not.toContain('focus-visible:ring-ring/50');
      expect(html).not.toContain('focus-visible:outline-hidden');
    }
  });

  it('ScrollArea viewport emits focus-ring-inset without translucent rings or outline-hidden', () => {
    const html = render(ScrollArea).body;
    expect(html).toContain('focus-ring-inset');
    expect(html).not.toContain('focus-visible:ring-ring/50');
    expect(html).not.toContain('focus-visible:outline-hidden');
  });

  it('Toggle emits focus-ring without translucent rings or outline-hidden', () => {
    for (const variant of ['default', 'outline', 'segmented'] as const) {
      const html = render(Toggle, { props: { variant } }).body;
      expect(html).toContain('focus-ring');
      expect(html).not.toContain('focus-visible:ring-ring/50');
      expect(html).not.toContain('focus-visible:outline-hidden');
    }
  });

  it('Badge emits focus-ring on default and focus-ring-destructive on destructive', () => {
    const defaultHtml = render(Badge, { props: { href: '/test', variant: 'default' } }).body;
    expect(defaultHtml).toContain('focus-ring');
    expect(defaultHtml).not.toContain('focus-visible:ring-ring/50');

    const destructiveHtml = render(Badge, {
      props: { href: '/test', variant: 'destructive' }
    }).body;
    expect(destructiveHtml).toContain('focus-ring-destructive');
    expect(destructiveHtml).not.toContain('focus-visible:ring-destructive/20');
    expect(destructiveHtml).not.toContain('focus-visible:ring-destructive/40');
  });

  it('LyricsPanel floating Sync pill applies mediaFocusRingClass', () => {
    const lyricsPanelSrc = readFileSync(
      resolve(here, 'components/file-browser/LyricsPanel.svelte'),
      'utf8'
    );
    const syncPillIdx = lyricsPanelSrc.indexOf('onclick={resumeFollow}');
    expect(syncPillIdx).toBeGreaterThan(-1);
    const syncPillBlock = lyricsPanelSrc.slice(syncPillIdx, syncPillIdx + 500);
    expect(syncPillBlock).toContain('mediaFocusRingClass');
  });
});
