import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AtRule, type Container, type Rule } from 'postcss';
import { describe, expect, it } from 'vitest';

const here = dirname(fileURLToPath(import.meta.url));
const appCssPath = resolve(here, '../app.css');
const appCss = readFileSync(appCssPath, 'utf8');

type Rgb = [number, number, number];
type Rgba = [number, number, number, number];

const BASE_SURFACES = ['--background', '--background-grouped', '--card'] as const;
const ELEVATED_SURFACES = ['--card-elevated', '--popover'] as const;
const SURFACES = [...BASE_SURFACES, ...ELEVATED_SURFACES] as const;

const FILLS = ['--muted', '--secondary'] as const;

function parseColor(value: string): Rgba {
  const trimmed = value.trim();
  const hexMatch = /^#([0-9a-fA-F]{6})$/.exec(trimmed);
  if (hexMatch) {
    const hex = hexMatch[1];
    return [
      parseInt(hex.slice(0, 2), 16),
      parseInt(hex.slice(2, 4), 16),
      parseInt(hex.slice(4, 6), 16),
      1
    ];
  }
  const rgbMatch =
    /^rgb\(\s*(\d+(?:\.\d+)?)\s+(\d+(?:\.\d+)?)\s+(\d+(?:\.\d+)?)\s*(?:\/\s*(\d+(?:\.\d+)?)\s*)?\)$/.exec(
      trimmed
    );
  if (rgbMatch) {
    return [
      Number(rgbMatch[1]),
      Number(rgbMatch[2]),
      Number(rgbMatch[3]),
      rgbMatch[4] === undefined ? 1 : Number(rgbMatch[4])
    ];
  }
  throw new Error(`Unsupported CSS color format: "${value}"`);
}

function compositeOver(fg: Rgba, bg: Rgb): Rgb {
  const [r, g, b, a] = fg;
  return [r * a + bg[0] * (1 - a), g * a + bg[1] * (1 - a), b * a + bg[2] * (1 - a)];
}

function toOpaqueRgb(value: string): Rgb {
  const [r, g, b, a] = parseColor(value);
  if (a !== 1) {
    throw new Error(`Expected opaque color, got "${value}"`);
  }
  return [r, g, b];
}

function srgbToLinear(channel255: number): number {
  const s = Math.max(0, Math.min(1, channel255 / 255));
  return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
}

function relativeLuminance(rgb: Rgb): number {
  const [r, g, b] = rgb.map(srgbToLinear);
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrastRatio(rgbA: Rgb, rgbB: Rgb): number {
  const l1 = relativeLuminance(rgbA);
  const l2 = relativeLuminance(rgbB);
  const lighter = Math.max(l1, l2);
  const darker = Math.min(l1, l2);
  return (lighter + 0.05) / (darker + 0.05);
}

function resolveToken(themeTokens: Record<string, string>, token: string): string {
  const seen = new Set<string>();
  let current = themeTokens[token];
  while (current !== undefined) {
    const varMatch = /^var\(\s*(--[a-zA-Z0-9-]+)\s*\)$/.exec(current.trim());
    if (!varMatch) return current.trim();
    const nextToken = varMatch[1];
    if (seen.has(nextToken)) {
      throw new Error(`Circular CSS var reference for "${token}"`);
    }
    seen.add(nextToken);
    current = themeTokens[nextToken];
  }
  throw new Error(`Missing CSS token: "${token}"`);
}

function collectDecls(root: Container): {
  light: Record<string, string>;
  dark: Record<string, string>;
  darkElevated: Record<string, string>;
  lightHighContrast: Record<string, string>;
  darkHighContrast: Record<string, string>;
  darkHighContrastElevated: Record<string, string>;
  darkNowPlaying: Record<string, string>;
} {
  const light: Record<string, string> = {};
  const dark: Record<string, string> = {};
  const darkElevated: Record<string, string> = {};
  const lightHighContrast: Record<string, string> = {};
  const darkHighContrast: Record<string, string> = {};
  const darkHighContrastElevated: Record<string, string> = {};
  const darkNowPlaying: Record<string, string> = {};

  const recordRule = (rule: Rule, target: Record<string, string>) => {
    rule.walkDecls(/^--/, (decl) => {
      target[decl.prop] = decl.value.trim();
    });
  };

  const hasDarkElevatedSelector = (selector: string) =>
    selector
      .split(',')
      .some(
        (part) => part.trim() === '.dark [data-elevated]' || part.trim() === '.dark[data-elevated]'
      );

  root.each((node) => {
    if (node.type === 'rule') {
      if (node.selector === ':root') recordRule(node, light);
      if (node.selector === '.dark') recordRule(node, dark);
      if (hasDarkElevatedSelector(node.selector)) recordRule(node, darkElevated);
      if (node.selector === '.dark.mh-np') recordRule(node, darkNowPlaying);
    } else if (node.type === 'atrule') {
      const atRule = node as AtRule;
      if (atRule.name === 'media' && atRule.params.includes('prefers-contrast: more')) {
        atRule.each((child) => {
          if (child.type === 'rule' && child.selector === ':root') {
            recordRule(child, lightHighContrast);
          } else if (child.type === 'rule' && child.selector === '.dark') {
            recordRule(child, darkHighContrast);
          } else if (child.type === 'rule' && hasDarkElevatedSelector(child.selector)) {
            recordRule(child, darkHighContrastElevated);
          }
        });
      }
    }
  });

  const resolvedDarkHighContrast = { ...dark, ...darkHighContrast };
  return {
    light,
    dark,
    darkElevated: { ...dark, ...darkElevated },
    lightHighContrast: { ...light, ...lightHighContrast },
    darkHighContrast: resolvedDarkHighContrast,
    darkHighContrastElevated: { ...resolvedDarkHighContrast, ...darkHighContrastElevated },
    darkNowPlaying: { ...dark, ...darkNowPlaying }
  };
}

const tokens = collectDecls(parse(appCss));

describe('muted foreground token contrast on surfaces and fills (WCAG 2.2 SC 1.4.3)', () => {
  it.each([
    ['light', tokens.light],
    ['dark', tokens.dark],
    ['light prefers-contrast: more', tokens.lightHighContrast],
    ['dark prefers-contrast: more', tokens.darkHighContrast]
  ])(
    'clears 4.5:1 for --muted-foreground directly on all base and elevated surfaces in %s',
    (label, themeTokens) => {
      const mutedFg = toOpaqueRgb(themeTokens['--muted-foreground']);

      for (const surface of SURFACES) {
        const surfaceRgb = toOpaqueRgb(themeTokens[surface]);
        expect(
          contrastRatio(mutedFg, surfaceRgb),
          `${label}: --muted-foreground on ${surface}`
        ).toBeGreaterThanOrEqual(4.5);
      }
    }
  );

  it.each([
    ['light', tokens.light],
    ['dark', tokens.dark],
    ['light prefers-contrast: more', tokens.lightHighContrast],
    ['dark prefers-contrast: more', tokens.darkHighContrast]
  ])(
    'clears 4.5:1 for --muted-foreground on --muted and --secondary fills over all surfaces in %s',
    (label, themeTokens) => {
      const mutedFg = toOpaqueRgb(themeTokens['--muted-foreground']);

      for (const surface of SURFACES) {
        const surfaceRgb = toOpaqueRgb(themeTokens[surface]);
        for (const fill of FILLS) {
          const fillBg = compositeOver(parseColor(themeTokens[fill]), surfaceRgb);
          expect(
            contrastRatio(mutedFg, fillBg),
            `${label}: --muted-foreground on ${fill} over ${surface}`
          ).toBeGreaterThanOrEqual(4.5);
        }
      }
    }
  );

  it('clears 4.5:1 for --muted-foreground on worst-case --chrome glass in light and dark modes', () => {
    const lightMutedFg = toOpaqueRgb(tokens.light['--muted-foreground']);
    const lightChromeWorst = compositeOver(parseColor(tokens.light['--chrome']), [0, 0, 0]);
    expect(contrastRatio(lightMutedFg, lightChromeWorst)).toBeGreaterThanOrEqual(4.5);

    const darkMutedFg = toOpaqueRgb(tokens.dark['--muted-foreground']);
    const darkChromeWorst = compositeOver(parseColor(tokens.dark['--chrome']), [255, 255, 255]);
    expect(contrastRatio(darkMutedFg, darkChromeWorst)).toBeGreaterThanOrEqual(4.5);
  });

  it.each([
    ['light', tokens.light, tokens.light],
    ['dark', tokens.dark, tokens.darkElevated],
    ['light prefers-contrast: more', tokens.lightHighContrast, tokens.lightHighContrast],
    ['dark prefers-contrast: more', tokens.darkHighContrast, tokens.darkHighContrastElevated]
  ])(
    'clears 4.5:1 for --muted-foreground-dim on base surfaces, elevated surfaces, and --accent hover fills in %s',
    (label, baseTokens, elevatedTokens) => {
      const baseDimFg = toOpaqueRgb(baseTokens['--muted-foreground-dim']);
      const elevatedDimFg = toOpaqueRgb(elevatedTokens['--muted-foreground-dim']);

      for (const surface of BASE_SURFACES) {
        const surfaceRgb = toOpaqueRgb(baseTokens[surface]);
        expect(
          contrastRatio(baseDimFg, surfaceRgb),
          `${label}: --muted-foreground-dim on ${surface}`
        ).toBeGreaterThanOrEqual(4.5);

        const accentBg = compositeOver(parseColor(baseTokens['--accent']), surfaceRgb);
        expect(
          contrastRatio(baseDimFg, accentBg),
          `${label}: --muted-foreground-dim on --accent over ${surface}`
        ).toBeGreaterThanOrEqual(4.5);
      }

      for (const surface of ELEVATED_SURFACES) {
        const surfaceRgb = toOpaqueRgb(elevatedTokens[surface]);
        expect(
          contrastRatio(elevatedDimFg, surfaceRgb),
          `${label}: elevated --muted-foreground-dim on ${surface}`
        ).toBeGreaterThanOrEqual(4.5);
      }

      expect(baseTokens['--muted-foreground-dim']).not.toBe(baseTokens['--muted-foreground']);
    }
  );

  it('clears 4.5:1 for .dark.mh-np --muted-foreground on --muted over the rgb(70,70,70) vibrancy floor', () => {
    const washFloor: Rgb = [70, 70, 70];
    const npMutedFill = parseColor(resolveToken(tokens.darkNowPlaying, '--muted'));
    const npMutedFg = parseColor(resolveToken(tokens.darkNowPlaying, '--muted-foreground'));

    const fillBg = compositeOver(npMutedFill, washFloor);
    const fgOverFill = compositeOver(npMutedFg, fillBg);
    expect(
      contrastRatio(fgOverFill, fillBg),
      '.dark.mh-np: --muted-foreground on --muted over rgb(70,70,70)'
    ).toBeGreaterThanOrEqual(4.5);
  });
});
