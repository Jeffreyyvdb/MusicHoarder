import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AtRule, type Container, type Rule } from 'postcss';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import { LinearProgress, Progress, ProgressRing } from '#lib/components/ui/progress/index.ts';
import { DOWNLOAD_RING_CIRCUMFERENCE, DOWNLOAD_RING_RADIUS } from '#lib/download-status.ts';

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

  it('tunes light --chart-4 and dark --chart-3/--chart-5 while keeping all five chart tokens >= 3.09:1', () => {
    expect(tokens.light['--chart-4']).toBe('oklch(0.58 0.14 60)');
    expect(tokens.dark['--chart-3']).toBe('oklch(0.67 0.15 280)');
    expect(tokens.dark['--chart-5']).toBe('oklch(0.68 0.18 330)');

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

    const lightChart4 = toOpaqueRgb(tokens.light['--chart-4']);
    expect(contrastRatio(lightChart4, lightCard)).toBeGreaterThanOrEqual(4.4);
    expect(contrastRatio(lightChart4, lightMutedOnCard)).toBeGreaterThanOrEqual(3.85);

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

    const darkChart3 = toOpaqueRgb(tokens.dark['--chart-3']);
    expect(contrastRatio(darkChart3, darkElevated)).toBeGreaterThanOrEqual(4.4);
    expect(contrastRatio(darkChart3, darkMutedOnElevated)).toBeGreaterThanOrEqual(3.4);

    const darkChart5 = toOpaqueRgb(tokens.dark['--chart-5']);
    expect(contrastRatio(darkChart5, darkElevated)).toBeGreaterThanOrEqual(4.4);
    expect(contrastRatio(darkChart5, darkMutedOnElevated)).toBeGreaterThanOrEqual(3.35);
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
  it('clears 3.0:1 for light --slider-track across base, bg-secondary, and bg-muted surfaces', () => {
    const track = toOpaqueRgb(tokens.light['--slider-track']);
    const bg = toOpaqueRgb(tokens.light['--background']);
    const grouped = toOpaqueRgb(tokens.light['--background-grouped']);
    const card = toOpaqueRgb(tokens.light['--card']);
    const secondary = parseColor(tokens.light['--secondary']);
    const muted = parseColor(tokens.light['--muted']);

    const secondaryOnBg = compositeOver(secondary, bg);
    const secondaryOnGrouped = compositeOver(secondary, grouped);
    const mutedOnBg = compositeOver(muted, bg);
    const mutedOnGrouped = compositeOver(muted, grouped);
    const nestedMutedOnBg = compositeOver(muted, mutedOnBg);

    expect(contrastRatio(track, bg), 'light --slider-track on --background').toBeGreaterThanOrEqual(
      3.0
    );
    expect(
      contrastRatio(track, grouped),
      'light --slider-track on --background-grouped'
    ).toBeGreaterThanOrEqual(3.0);
    expect(contrastRatio(track, card), 'light --slider-track on --card').toBeGreaterThanOrEqual(
      3.0
    );
    expect(
      contrastRatio(track, secondaryOnBg),
      'light --slider-track on bg-secondary over --background'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(track, secondaryOnGrouped),
      'light --slider-track on bg-secondary over --background-grouped'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(track, mutedOnBg),
      'light --slider-track on bg-muted over --background'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(track, mutedOnGrouped),
      'light --slider-track on bg-muted over --background-grouped'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(track, nestedMutedOnBg),
      'light --slider-track on nested bg-muted'
    ).toBeGreaterThanOrEqual(3.0);
  });

  it('clears 3.0:1 for dark --slider-track across base, bg-secondary, and bg-muted surfaces', () => {
    const track = toOpaqueRgb(tokens.dark['--slider-track']);
    const bg = toOpaqueRgb(tokens.dark['--background']);
    const card = toOpaqueRgb(tokens.dark['--card']);
    const elevated = toOpaqueRgb(tokens.dark['--card-elevated']);
    const secondary = parseColor(tokens.dark['--secondary']);
    const muted = parseColor(tokens.dark['--muted']);

    const secondaryOnBg = compositeOver(secondary, bg);
    const secondaryOnCard = compositeOver(secondary, card);
    const mutedOnBg = compositeOver(muted, bg);
    const mutedOnCard = compositeOver(muted, card);
    const mutedOnElevated = compositeOver(muted, elevated);

    expect(contrastRatio(track, bg), 'dark --slider-track on --background').toBeGreaterThanOrEqual(
      3.0
    );
    expect(contrastRatio(track, card), 'dark --slider-track on --card').toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(track, elevated),
      'dark --slider-track on --card-elevated'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(track, secondaryOnBg),
      'dark --slider-track on bg-secondary over --background'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(track, secondaryOnCard),
      'dark --slider-track on bg-secondary over --card'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(track, mutedOnBg),
      'dark --slider-track on bg-muted over --background'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(track, mutedOnCard),
      'dark --slider-track on bg-muted over --card'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(track, mutedOnElevated),
      'dark --slider-track on bg-muted over --card-elevated'
    ).toBeGreaterThanOrEqual(3.0);
  });

  it('clears 3.0:1 for prefers-contrast: more --slider-track across light and dark bg-secondary and bg-muted surfaces', () => {
    const lightTrack = toOpaqueRgb(tokens.lightHighContrast['--slider-track']);
    const lightBg = toOpaqueRgb(tokens.lightHighContrast['--background']);
    const lightGrouped = toOpaqueRgb(tokens.lightHighContrast['--background-grouped']);
    const lightSecondary = parseColor(tokens.lightHighContrast['--secondary']);
    const lightMuted = parseColor(tokens.lightHighContrast['--muted']);

    expect(
      contrastRatio(lightTrack, compositeOver(lightSecondary, lightBg)),
      'light high-contrast --slider-track on bg-secondary over --background'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(lightTrack, compositeOver(lightSecondary, lightGrouped)),
      'light high-contrast --slider-track on bg-secondary over --background-grouped'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(lightTrack, compositeOver(lightMuted, lightBg)),
      'light high-contrast --slider-track on bg-muted over --background'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(lightTrack, compositeOver(lightMuted, lightGrouped)),
      'light high-contrast --slider-track on bg-muted over --background-grouped'
    ).toBeGreaterThanOrEqual(3.0);

    const darkTrack = toOpaqueRgb(tokens.darkHighContrast['--slider-track']);
    const darkBg = toOpaqueRgb(tokens.darkHighContrast['--background']);
    const darkCard = toOpaqueRgb(tokens.darkHighContrast['--card']);
    const darkElevated = toOpaqueRgb(tokens.darkHighContrast['--card-elevated']);
    const darkSecondary = parseColor(tokens.darkHighContrast['--secondary']);
    const darkMuted = parseColor(tokens.darkHighContrast['--muted']);

    expect(
      contrastRatio(darkTrack, compositeOver(darkSecondary, darkBg)),
      'dark high-contrast --slider-track on bg-secondary over --background'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(darkTrack, compositeOver(darkSecondary, darkCard)),
      'dark high-contrast --slider-track on bg-secondary over --card'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(darkTrack, compositeOver(darkMuted, darkBg)),
      'dark high-contrast --slider-track on bg-muted over --background'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(darkTrack, compositeOver(darkMuted, darkCard)),
      'dark high-contrast --slider-track on bg-muted over --card'
    ).toBeGreaterThanOrEqual(3.0);
    expect(
      contrastRatio(darkTrack, compositeOver(darkMuted, darkElevated)),
      'dark high-contrast --slider-track on bg-muted over --card-elevated'
    ).toBeGreaterThanOrEqual(3.0);
  });

  it('renders ProgressRing, LinearProgress, and Progress with slider-track tokens, reduced-motion, and forced-colors classes', () => {
    const ring = render(ProgressRing, {
      props: {
        radius: DOWNLOAD_RING_RADIUS,
        circumference: DOWNLOAD_RING_CIRCUMFERENCE,
        dashOffset: DOWNLOAD_RING_CIRCUMFERENCE * 0.5,
        strokeWidth: 2.5,
        class: 'size-11'
      }
    });
    expect(ring.body).toContain('aria-hidden="true"');
    expect(ring.body).toContain('text-slider-track');
    expect(ring.body).toContain('text-primary');
    expect(ring.body).toContain('motion-reduce:transition-none');
    expect(ring.body).toContain('forced-colors:text-[CanvasText]');
    expect(ring.body).toContain('forced-colors:text-[Highlight]');
    expect(ring.body).not.toContain('text-separator');

    const linear = render(LinearProgress, {
      props: { value: 2, max: 4, label: 'Songs downloaded' }
    });
    expect(linear.body).toContain('<progress');
    expect(linear.body).toContain('aria-label="Songs downloaded"');
    expect(linear.body).toContain('motion-reduce:transition-none');

    const progress = render(Progress, {
      props: { value: 50, max: 100 }
    });
    expect(progress.body).toContain('border-slider-track');
    expect(progress.body).toContain('forced-colors:border-[CanvasText]');
    expect(progress.body).toContain('motion-reduce:transition-none');
    expect(progress.body).toContain('forced-colors:bg-[Highlight]');
    expect(progress.body).not.toContain('border-control-border');
  });
});
