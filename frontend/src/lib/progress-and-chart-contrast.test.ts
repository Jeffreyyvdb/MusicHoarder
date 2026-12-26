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

function srgbToLinear(channel255: number): number {
  const s = Math.max(0, Math.min(1, channel255 / 255));
  return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
}

function linearToSrgb(linear: number): number {
  const clamped = Math.max(0, Math.min(1, linear));
  const s = clamped <= 0.0031308 ? 12.92 * clamped : 1.055 * clamped ** (1 / 2.4) - 0.055;
  return s * 255;
}

function oklchToRgb(l: number, c: number, hDeg: number): Rgb {
  const hRad = (hDeg * Math.PI) / 180;
  const a = c * Math.cos(hRad);
  const b = c * Math.sin(hRad);

  const lPrime = l + 0.3963377774 * a + 0.2158037573 * b;
  const mPrime = l - 0.1055613458 * a - 0.0638541728 * b;
  const sPrime = l - 0.0894841775 * a - 1.291485548 * b;

  const l3 = lPrime * lPrime * lPrime;
  const m3 = mPrime * mPrime * mPrime;
  const s3 = sPrime * sPrime * sPrime;

  return [
    linearToSrgb(+4.0767416621 * l3 - 3.3077115913 * m3 + 0.2309699292 * s3),
    linearToSrgb(-1.2684380046 * l3 + 2.6097574011 * m3 - 0.3413193965 * s3),
    linearToSrgb(-0.0041960863 * l3 - 0.7034186147 * m3 + 1.707614701 * s3)
  ];
}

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
  const oklchMatch = /^oklch\(\s*(\d+(?:\.\d+)?)\s+(\d+(?:\.\d+)?)\s+(\d+(?:\.\d+)?)\s*\)$/.exec(
    trimmed
  );
  if (oklchMatch) {
    const [r, g, b] = oklchToRgb(
      Number(oklchMatch[1]),
      Number(oklchMatch[2]),
      Number(oklchMatch[3])
    );
    return [r, g, b, 1];
  }
  throw new Error(`Unsupported CSS color format: "${value}"`);
}

function toOpaqueRgb(value: string): Rgb {
  const [r, g, b, a] = parseColor(value);
  if (a !== 1) {
    throw new Error(`Expected opaque color, got "${value}"`);
  }
  return [r, g, b];
}

function compositeOver(fg: Rgba, bg: Rgb): Rgb {
  const [r, g, b, a] = fg;
  return [r * a + bg[0] * (1 - a), g * a + bg[1] * (1 - a), b * a + bg[2] * (1 - a)];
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
const CHART_TOKENS = ['--chart-1', '--chart-2', '--chart-3', '--chart-4', '--chart-5'] as const;

describe('track outline --control-border and OKLCH --chart-* contrast (WCAG 2.2 SC 1.4.11, G209)', () => {
  it('clears 3.0:1 for light --control-border across card, sidebar, and grouped surfaces', () => {
    const border = toOpaqueRgb(tokens.light['--control-border']);
    expect(contrastRatio(border, toOpaqueRgb(tokens.light['--card']))).toBeGreaterThanOrEqual(3.4);
    expect(contrastRatio(border, toOpaqueRgb(tokens.light['--sidebar']))).toBeGreaterThanOrEqual(
      3.15
    );
    expect(
      contrastRatio(border, toOpaqueRgb(tokens.light['--background-grouped']))
    ).toBeGreaterThanOrEqual(3.05);
  });

  it('clears 3.0:1 for dark --control-border across background, card, and elevated card surfaces', () => {
    const border = toOpaqueRgb(tokens.dark['--control-border']);
    expect(contrastRatio(border, toOpaqueRgb(tokens.dark['--background']))).toBeGreaterThanOrEqual(
      5.0
    );
    expect(contrastRatio(border, toOpaqueRgb(tokens.dark['--card']))).toBeGreaterThanOrEqual(4.05);
    expect(
      contrastRatio(border, toOpaqueRgb(tokens.dark['--card-elevated']))
    ).toBeGreaterThanOrEqual(3.3);
  });

  it('clears 3.0:1 for high-contrast --control-border across light and dark surfaces', () => {
    const lightBorder = toOpaqueRgb(tokens.lightHighContrast['--control-border']);
    expect(
      contrastRatio(lightBorder, toOpaqueRgb(tokens.lightHighContrast['--card']))
    ).toBeGreaterThanOrEqual(5.9);
    expect(
      contrastRatio(lightBorder, toOpaqueRgb(tokens.lightHighContrast['--background-grouped']))
    ).toBeGreaterThanOrEqual(5.0);

    const darkBorder = toOpaqueRgb(tokens.darkHighContrast['--control-border']);
    expect(
      contrastRatio(darkBorder, toOpaqueRgb(tokens.darkHighContrast['--background']))
    ).toBeGreaterThanOrEqual(7.0);
    expect(
      contrastRatio(darkBorder, toOpaqueRgb(tokens.darkHighContrast['--card']))
    ).toBeGreaterThanOrEqual(5.9);
    expect(
      contrastRatio(darkBorder, toOpaqueRgb(tokens.darkHighContrast['--card-elevated']))
    ).toBeGreaterThanOrEqual(4.8);
  });

  it('keeps all five chart tokens at 3:1 or more', () => {
    const lightCard = toOpaqueRgb(tokens.light['--card']);
    const lightMutedOnCard = compositeOver(parseColor(tokens.light['--muted']), lightCard);
    for (const token of CHART_TOKENS) {
      const fill = toOpaqueRgb(tokens.light[token]);
      expect(contrastRatio(fill, lightCard), `light ${token} on --card`).toBeGreaterThanOrEqual(
        3.0
      );
      expect(
        contrastRatio(fill, lightMutedOnCard),
        `light ${token} on bg-muted over --card`
      ).toBeGreaterThanOrEqual(3.09);
    }

    const darkElevated = toOpaqueRgb(tokens.dark['--card-elevated']);
    const darkMutedOnElevated = compositeOver(parseColor(tokens.dark['--muted']), darkElevated);
    for (const token of CHART_TOKENS) {
      const fill = toOpaqueRgb(tokens.dark[token]);
      expect(
        contrastRatio(fill, darkElevated),
        `dark ${token} on --card-elevated`
      ).toBeGreaterThanOrEqual(3.0);
      expect(
        contrastRatio(fill, darkMutedOnElevated),
        `dark ${token} on bg-muted over --card-elevated`
      ).toBeGreaterThanOrEqual(3.09);
    }
  });

  it('keeps --primary, --warning, and --muted-foreground >= 3.09:1 against translucent --muted tracks', () => {
    const lightCard = toOpaqueRgb(tokens.light['--card']);
    const lightMutedOnCard = compositeOver(parseColor(tokens.light['--muted']), lightCard);
    const darkElevated = toOpaqueRgb(tokens.dark['--card-elevated']);
    const darkMutedOnElevated = compositeOver(parseColor(tokens.dark['--muted']), darkElevated);

    for (const token of ['--primary', '--warning', '--muted-foreground'] as const) {
      expect(
        contrastRatio(toOpaqueRgb(tokens.light[token]), lightMutedOnCard),
        `light ${token} on bg-muted`
      ).toBeGreaterThanOrEqual(3.09);
      expect(
        contrastRatio(toOpaqueRgb(tokens.dark[token]), darkMutedOnElevated),
        `dark ${token} on bg-muted`
      ).toBeGreaterThanOrEqual(3.09);
    }
  });
});

describe('progress track --slider-track contrast (WCAG 2.2 SC 1.4.11, G207/G209)', () => {
  it.each([
    ['light', [] as string[], '--background'],
    ['light', [] as string[], '--background-grouped'],
    ['light', [] as string[], '--card'],
    ['light', ['--secondary'], '--background'],
    ['light', ['--secondary'], '--background-grouped'],
    ['light', ['--muted'], '--background'],
    ['light', ['--muted'], '--background-grouped'],
    ['light', ['--muted', '--muted'], '--background'],
    ['dark', [] as string[], '--background'],
    ['dark', [] as string[], '--card'],
    ['dark', [] as string[], '--card-elevated'],
    ['dark', ['--secondary'], '--background'],
    ['dark', ['--secondary'], '--card'],
    ['dark', ['--muted'], '--background'],
    ['dark', ['--muted'], '--card'],
    ['dark', ['--muted'], '--card-elevated'],
    ['lightHighContrast', ['--secondary'], '--background'],
    ['lightHighContrast', ['--secondary'], '--background-grouped'],
    ['lightHighContrast', ['--muted'], '--background'],
    ['lightHighContrast', ['--muted'], '--background-grouped'],
    ['darkHighContrast', ['--secondary'], '--background'],
    ['darkHighContrast', ['--secondary'], '--card'],
    ['darkHighContrast', ['--muted'], '--background'],
    ['darkHighContrast', ['--muted'], '--card'],
    ['darkHighContrast', ['--muted'], '--card-elevated']
  ] as const)('%s --slider-track on %s over %s', (theme, fills, surface) => {
    const themeTokens = tokens[theme];
    const track = toOpaqueRgb(themeTokens['--slider-track']);
    let background = toOpaqueRgb(themeTokens[surface]);
    for (const fill of fills) {
      background = compositeOver(parseColor(themeTokens[fill]), background);
    }
    const fillLabel =
      fills.length === 0
        ? surface
        : fills.length === 2
          ? 'nested bg-muted'
          : `bg-${fills[0].slice(2)} over ${surface}`;
    const themeLabel =
      theme === 'lightHighContrast'
        ? 'light high-contrast'
        : theme === 'darkHighContrast'
          ? 'dark high-contrast'
          : theme;
    expect(
      contrastRatio(track, background),
      `${themeLabel} --slider-track on ${fillLabel}`
    ).toBeGreaterThanOrEqual(3.0);
  });
});
