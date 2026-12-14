import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AtRule, type Container, type Rule } from 'postcss';
import { parse as parseSvelte } from 'svelte/compiler';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import LinearProgress from './components/ui/progress/linear-progress.svelte';
import Progress from './components/ui/progress/progress.svelte';
import { categoryMeta, originMeta } from './storage-usage-meta.ts';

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

function collectStaticStrings(node: unknown, out: string[]): void {
  if (Array.isArray(node)) {
    for (const item of node) collectStaticStrings(item, out);
    return;
  }
  if (!node || typeof node !== 'object') return;
  const record = node as Record<string, unknown>;
  if (record.type === 'Text' && typeof record.data === 'string') {
    out.push(record.data);
    return;
  }
  if (record.type === 'Literal' && typeof record.value === 'string') {
    out.push(record.value);
    return;
  }
  if (
    record.type === 'TemplateElement' &&
    record.value &&
    typeof (record.value as Record<string, unknown>).raw === 'string'
  ) {
    out.push((record.value as Record<string, unknown>).raw as string);
    return;
  }
  for (const [key, value] of Object.entries(record)) {
    if (key === 'metadata' || key === 'parent') continue;
    collectStaticStrings(value, out);
  }
}

function readStaticAttr(attributes: unknown[], name: string): string | null {
  for (const attr of attributes) {
    if (!attr || typeof attr !== 'object') continue;
    const a = attr as Record<string, unknown>;
    if (a.type !== 'Attribute' || a.name !== name) continue;
    const parts: string[] = [];
    collectStaticStrings(a.value, parts);
    return parts.join(' ');
  }
  return null;
}

function hasToken(classText: string, token: string): boolean {
  return classText.split(/\s+/).includes(token);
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

  it('keeps storage-usage-meta.ts chart utility class mappings unchanged', () => {
    expect(categoryMeta('library').color).toBe('bg-chart-1');
    expect(categoryMeta('source').color).toBe('bg-chart-2');
    expect(categoryMeta('synced').color).toBe('bg-chart-3');
    expect(categoryMeta('staging').color).toBe('bg-chart-4');
    expect(categoryMeta('videos').color).toBe('bg-chart-5');

    expect(originMeta('spotifyLiked').color).toBe('bg-chart-1');
    expect(originMeta('spotifyPlaylist').color).toBe('bg-chart-2');
    expect(originMeta('deezerPlaylist').color).toBe('bg-chart-3');
    expect(originMeta('directUrl').color).toBe('bg-chart-4');
    expect(originMeta('albumCompletion').color).toBe('bg-chart-5');
  });
});

describe('progress and storage bar tracks render 1px --control-border outlines', () => {
  it('styles LinearProgress with 1px solid var(--control-border) and 6px default height', () => {
    const rendered = render(LinearProgress, {
      props: { value: 0.4, label: 'Scan progress' }
    }).body;
    expect(rendered).toContain('mh-progress');

    const src = readFileSync(
      resolve(here, 'components/ui/progress/linear-progress.svelte'),
      'utf8'
    );
    const ast = parseSvelte(src, { modern: true });
    expect(ast.css).not.toBeNull();
    const styleCss = src.slice(ast.css!.content.start, ast.css!.content.end);
    const css = parse(styleCss);
    const decls: Record<string, string> = {};
    css.walkRules('.mh-progress', (rule) => {
      rule.walkDecls((decl) => {
        decls[decl.prop] = decl.value.trim();
      });
    });

    expect(decls['block-size']).toBe('0.375rem');
    expect(decls.border).toBe('1px solid var(--control-border)');
    expect(decls['background-color']).toBe('var(--muted)');
    expect(decls['box-shadow']).toBeUndefined();
  });

  it('styles Progress with border, border-control-border, h-1.5, and bg-muted', () => {
    const rendered = render(Progress, {
      props: { value: 42, 'aria-label': 'Stage progress' }
    }).body;
    const classMatch = /data-slot="progress"\s+class="([^"]+)"/.exec(rendered);
    expect(classMatch).not.toBeNull();
    const cls = classMatch![1];
    expect(hasToken(cls, 'bg-muted')).toBe(true);
    expect(hasToken(cls, 'border-control-border')).toBe(true);
    expect(hasToken(cls, 'h-1.5')).toBe(true);
    expect(hasToken(cls, 'border')).toBe(true);
    expect(hasToken(cls, 'h-1')).toBe(false);
  });

  it('does not clip Progress height in PipelineStageCard', () => {
    const src = readFileSync(resolve(here, 'components/pipeline/PipelineStageCard.svelte'), 'utf8');
    expect(src).not.toContain('h-[3px]');
  });

  it.each([
    {
      rel: 'components/v2/StorageBreakdownDialog.svelte',
      expectedOutlinedTracks: 3
    },
    {
      rel: 'components/directories/DirectoryTreeRow.svelte',
      expectedOutlinedTracks: 1
    },
    {
      rel: 'components/file-browser/AlbumPage.svelte',
      expectedOutlinedTracks: 1
    },
    {
      rel: 'components/v2/AppSidebarV2.svelte',
      expectedOutlinedTracks: 1
    },
    {
      rel: 'components/v2/GroupHubV2.svelte',
      expectedOutlinedTracks: 1
    },
    {
      rel: 'components/v2/AccountPanel.svelte',
      expectedOutlinedTracks: 1
    }
  ])(
    'applies real 1px border-control-border to bar tracks in $rel',
    ({ rel, expectedOutlinedTracks }) => {
      const src = readFileSync(resolve(here, rel), 'utf8');
      const ast = parseSvelte(src, { modern: true });
      const outlinedTracks: string[] = [];

      const visit = (node: unknown): void => {
        if (Array.isArray(node)) {
          for (const item of node) visit(item);
          return;
        }
        if (!node || typeof node !== 'object') return;
        const record = node as Record<string, unknown>;
        if (record.type === 'RegularElement') {
          const attrs = Array.isArray(record.attributes) ? record.attributes : [];
          const cls = readStaticAttr(attrs, 'class') ?? '';
          if (
            hasToken(cls, 'rounded-full') &&
            hasToken(cls, 'overflow-hidden') &&
            (hasToken(cls, 'bg-muted') || hasToken(cls, 'bg-secondary')) &&
            hasToken(cls, 'border') &&
            hasToken(cls, 'border-control-border')
          ) {
            expect(hasToken(cls, 'h-[3px]'), `${rel} track should not be h-[3px]`).toBe(false);
            expect(hasToken(cls, 'h-1'), `${rel} track should not be h-1`).toBe(false);
            outlinedTracks.push(cls);
          }
        }
        for (const [key, value] of Object.entries(record)) {
          if (key === 'metadata' || key === 'parent') continue;
          visit(value);
        }
      };

      visit(ast.fragment);
      expect(outlinedTracks.length, `${rel} outlined bar track count`).toBe(expectedOutlinedTracks);
    }
  );
});
