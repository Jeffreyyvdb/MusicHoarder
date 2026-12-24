import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AtRule, type Container, type Rule } from 'postcss';
import { describe, expect, it } from 'vitest';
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

  it('resolves focus-ring utility conflicts cleanly in cn()', () => {
    expect(cn('focus-ring', 'focus-ring-destructive')).toBe('focus-ring-destructive');
    expect(cn('focus-ring', 'focus-ring-inset')).toBe('focus-ring-inset');
  });
});
