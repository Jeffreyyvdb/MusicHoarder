import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AtRule, type Container, type Rule } from 'postcss';
import { describe, expect, it } from 'vitest';
import { toneFills } from './background-work/tone.ts';
import type { BackgroundTone } from './background-work/types.ts';

const here = dirname(fileURLToPath(import.meta.url));
const appCssPath = resolve(here, '../app.css');
const appCss = readFileSync(appCssPath, 'utf8');

type Rgb = [number, number, number];
type Rgba = [number, number, number, number];

const VIZ_TONES: readonly BackgroundTone[] = [
  'good',
  'neutral',
  'ai',
  'pending',
  'warning',
  'bad',
  'muted'
];

const VIZ_TOKENS = VIZ_TONES.map((tone) => `--viz-${tone}`);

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

function withAlpha(color: Rgb, alpha: number): Rgba {
  return [color[0], color[1], color[2], alpha];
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

function linearToSrgb(linear: number): number {
  const clamped = Math.max(0, Math.min(1, linear));
  const s = clamped <= 0.0031308 ? 12.92 * clamped : 1.055 * clamped ** (1 / 2.4) - 0.055;
  return s * 255;
}

function rgbToOklab([r255, g255, b255]: Rgb): [number, number, number] {
  const r = srgbToLinear(r255);
  const g = srgbToLinear(g255);
  const b = srgbToLinear(b255);

  const l = Math.cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
  const m = Math.cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
  const s = Math.cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);

  return [
    0.2104542553 * l + 0.793617785 * m - 0.0040720468 * s,
    1.9779984951 * l - 2.428592205 * m + 0.4505937099 * s,
    0.0259040371 * l + 0.7827717662 * m - 0.808675766 * s
  ];
}

function oklabToRgb([L, a, b]: [number, number, number]): Rgb {
  const lPrime = L + 0.3963377774 * a + 0.2158037573 * b;
  const mPrime = L - 0.1055613458 * a - 0.0638541728 * b;
  const sPrime = L - 0.0894841775 * a - 1.291485548 * b;

  const l = lPrime * lPrime * lPrime;
  const m = mPrime * mPrime * mPrime;
  const s = sPrime * sPrime * sPrime;

  return [
    linearToSrgb(+4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s),
    linearToSrgb(-1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s),
    linearToSrgb(-0.0041960863 * l - 0.7034186147 * m + 1.707614701 * s)
  ];
}

function mixOklab(colorA: Rgb, weightA: number, colorB: Rgb): Rgb {
  const labA = rgbToOklab(colorA);
  const labB = rgbToOklab(colorB);
  const wB = 1 - weightA;
  return oklabToRgb([
    labA[0] * weightA + labB[0] * wB,
    labA[1] * weightA + labB[1] * wB,
    labA[2] * weightA + labB[2] * wB
  ]);
}

function resolveFill(fill: string, themeTokens: Record<string, string>): Rgb {
  const varMatch = /^var\((--[a-z0-9-]+)\)$/.exec(fill.trim());
  if (varMatch) {
    return toOpaqueRgb(themeTokens[varMatch[1]]);
  }
  const mixMatch =
    /^color-mix\(in oklab,\s*var\((--[a-z0-9-]+)\)\s*(\d+(?:\.\d+)?)%,\s*var\((--[a-z0-9-]+)\)\)$/.exec(
      fill.trim()
    );
  if (mixMatch) {
    const base = toOpaqueRgb(themeTokens[mixMatch[1]]);
    const pct = Number(mixMatch[2]) / 100;
    const target = toOpaqueRgb(themeTokens[mixMatch[3]]);
    return mixOklab(base, pct, target);
  }
  throw new Error(`Unsupported fill expression: "${fill}"`);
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

function collectDecls(root: Container): {
  light: Record<string, string>;
  dark: Record<string, string>;
  lightHighContrast: Record<string, string>;
  darkHighContrast: Record<string, string>;
} {
  const light: Record<string, string> = {};
  const dark: Record<string, string> = {};
  const lightHighContrast: Record<string, string> = {};
  const darkHighContrast: Record<string, string> = {};

  const recordRule = (rule: Rule, target: Record<string, string>) => {
    rule.walkDecls(/^--/, (decl) => {
      target[decl.prop] = decl.value.trim();
    });
  };

  root.each((node) => {
    if (node.type === 'rule') {
      if (node.selector === ':root') recordRule(node, light);
      if (node.selector === '.dark') recordRule(node, dark);
    } else if (node.type === 'atrule') {
      const atRule = node as AtRule;
      if (atRule.name === 'media' && atRule.params.includes('prefers-contrast: more')) {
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
    darkHighContrast: { ...dark, ...darkHighContrast }
  };
}

const tokens = collectDecls(parse(appCss));

describe('semantic warning token contrast (WCAG 2.2 SC 1.4.3 & SC 1.4.11)', () => {
  it('clears 4.5:1 for light-mode --warning-text on bg-warning/15 pills across surfaces', () => {
    const warningFill = toOpaqueRgb(tokens.light['--warning']);
    const warningText = toOpaqueRgb(tokens.light['--warning-text']);

    for (const surface of ['--card', '--sidebar', '--background-grouped']) {
      const surfaceRgb = toOpaqueRgb(tokens.light[surface]);
      const pillBg = compositeOver(withAlpha(warningFill, 0.15), surfaceRgb);
      expect(contrastRatio(warningText, pillBg)).toBeGreaterThanOrEqual(4.5);
    }
  });

  it('clears 6.0:1 for light prefers-contrast: more --warning-text on bg-warning/15 pills', () => {
    const warningFill = toOpaqueRgb(tokens.lightHighContrast['--warning']);
    const warningText = toOpaqueRgb(tokens.lightHighContrast['--warning-text']);

    for (const surface of ['--card', '--sidebar', '--background-grouped']) {
      const surfaceRgb = toOpaqueRgb(tokens.lightHighContrast[surface]);
      const pillBg = compositeOver(withAlpha(warningFill, 0.15), surfaceRgb);
      expect(contrastRatio(warningText, pillBg)).toBeGreaterThanOrEqual(6.0);
    }
  });

  it('clears 4.5:1 for dark-mode --warning-text on bg-warning/15 pills across surfaces', () => {
    for (const themeTokens of [tokens.dark, tokens.darkHighContrast]) {
      const warningFill = toOpaqueRgb(themeTokens['--warning']);
      const warningText = toOpaqueRgb(themeTokens['--warning-text']);

      for (const surface of ['--card', '--card-elevated', '--sidebar', '--background-grouped']) {
        const surfaceRgb = toOpaqueRgb(themeTokens[surface]);
        const pillBg = compositeOver(withAlpha(warningFill, 0.15), surfaceRgb);
        expect(contrastRatio(warningText, pillBg)).toBeGreaterThanOrEqual(4.5);
      }
    }
  });

  it('clears 3.0:1 for standalone light-mode --warning indicators and 4.5:1 with black chip text', () => {
    const warningFill = toOpaqueRgb(tokens.light['--warning']);
    const cardRgb = toOpaqueRgb(tokens.light['--card']);
    const mutedOnCard = compositeOver(parseColor(tokens.light['--muted']), cardRgb);

    for (const surface of ['--card', '--sidebar', '--background-grouped']) {
      expect(contrastRatio(warningFill, toOpaqueRgb(tokens.light[surface]))).toBeGreaterThanOrEqual(
        3.0
      );
    }
    expect(contrastRatio(warningFill, mutedOnCard)).toBeGreaterThanOrEqual(3.0);
    // Preserves bg-warning text-black chips (e.g. TimelineList, YourLibraryV2)
    expect(contrastRatio(warningFill, [0, 0, 0])).toBeGreaterThanOrEqual(4.5);
  });

  it.each([
    ['light', tokens.light],
    ['dark', tokens.dark],
    ['light prefers-contrast: more', tokens.lightHighContrast],
    ['dark prefers-contrast: more', tokens.darkHighContrast]
  ])(
    'clears 3.0:1 for DownloadButton partial-failure rings over --secondary and black icon on --warning in %s',
    (_label, themeTokens) => {
      const secondaryFill = parseColor(themeTokens['--secondary']);
      const destructiveText = toOpaqueRgb(themeTokens['--destructive-text']);
      const warningText = toOpaqueRgb(themeTokens['--warning-text']);
      const warningFill = toOpaqueRgb(themeTokens['--warning']);

      for (const surface of ['--background', '--background-grouped', '--card', '--card-elevated']) {
        const surfaceRgb = toOpaqueRgb(themeTokens[surface]);
        const secondaryOnSurface = compositeOver(secondaryFill, surfaceRgb);
        expect(
          contrastRatio(destructiveText, secondaryOnSurface),
          `--destructive-text on --secondary over ${surface}`
        ).toBeGreaterThanOrEqual(3.0);
        expect(
          contrastRatio(warningText, secondaryOnSurface),
          `--warning-text on --secondary over ${surface}`
        ).toBeGreaterThanOrEqual(3.0);
      }

      expect(contrastRatio([0, 0, 0], warningFill), '#000000 on --warning').toBeGreaterThanOrEqual(
        3.0
      );
    }
  );
});

describe('chart --viz-* tokens and toneFills() contrast (WCAG 2.2 SC 1.4.11)', () => {
  it('clears 3.0:1 for all seven light-mode --viz-* tokens on card, grouped, and muted surfaces', () => {
    const cardRgb = toOpaqueRgb(tokens.light['--card']);
    const groupedRgb = toOpaqueRgb(tokens.light['--background-grouped']);
    const mutedOnCard = compositeOver(parseColor(tokens.light['--muted']), cardRgb);

    for (const token of VIZ_TOKENS) {
      const color = toOpaqueRgb(tokens.light[token]);
      expect(contrastRatio(color, cardRgb), `${token} on --card`).toBeGreaterThanOrEqual(3.0);
      expect(
        contrastRatio(color, groupedRgb),
        `${token} on --background-grouped`
      ).toBeGreaterThanOrEqual(3.0);
      expect(contrastRatio(color, mutedOnCard), `${token} on --muted`).toBeGreaterThanOrEqual(3.0);
    }
  });

  it('clears 3.0:1 for all seven dark-mode --viz-* tokens on card, card-elevated, and muted surfaces', () => {
    const cardRgb = toOpaqueRgb(tokens.dark['--card']);
    const elevatedRgb = toOpaqueRgb(tokens.dark['--card-elevated']);
    const mutedOnCard = compositeOver(parseColor(tokens.dark['--muted']), cardRgb);

    for (const token of VIZ_TOKENS) {
      const color = toOpaqueRgb(tokens.dark[token]);
      expect(contrastRatio(color, cardRgb), `${token} on --card`).toBeGreaterThanOrEqual(3.0);
      expect(
        contrastRatio(color, elevatedRgb),
        `${token} on --card-elevated`
      ).toBeGreaterThanOrEqual(3.0);
      expect(contrastRatio(color, mutedOnCard), `${token} on --muted`).toBeGreaterThanOrEqual(3.0);
    }
  });

  it.each([
    ['light prefers-contrast: more', tokens.lightHighContrast],
    ['dark prefers-contrast: more', tokens.darkHighContrast]
  ])(
    'clears 4.5:1 for all seven --viz-* tokens on card and card-elevated in %s',
    (_label, themeTokens) => {
      const cardRgb = toOpaqueRgb(themeTokens['--card']);
      const elevatedRgb = toOpaqueRgb(themeTokens['--card-elevated']);

      for (const token of VIZ_TOKENS) {
        const color = toOpaqueRgb(themeTokens[token]);
        expect(contrastRatio(color, cardRgb), `${token} on --card`).toBeGreaterThanOrEqual(4.5);
        expect(
          contrastRatio(color, elevatedRgb),
          `${token} on --card-elevated`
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
    'keeps every toneFills() oklab repeat step at or above 3.0:1 on card and card-elevated in %s',
    (_label, themeTokens) => {
      const cardRgb = toOpaqueRgb(themeTokens['--card']);
      const elevatedRgb = toOpaqueRgb(themeTokens['--card-elevated']);

      for (const tone of VIZ_TONES) {
        const fills = toneFills([tone, tone, tone, tone]);
        for (const [index, fill] of fills.entries()) {
          const fillRgb = resolveFill(fill, themeTokens);
          expect(
            contrastRatio(fillRgb, cardRgb),
            `${tone}[${index}] (${fill}) on --card`
          ).toBeGreaterThanOrEqual(3.0);
          expect(
            contrastRatio(fillRgb, elevatedRgb),
            `${tone}[${index}] (${fill}) on --card-elevated`
          ).toBeGreaterThanOrEqual(3.0);
        }
      }
    }
  );
});
