import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AtRule, type Container, type Rule } from 'postcss';
import { describe, expect, it } from 'vitest';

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

function relativeLuminanceRgb([r, g, b]: [number, number, number]): number {
  const [rl, gl, bl] = [r, g, b].map((c) => {
    const s = c / 255;
    return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * rl + 0.7152 * gl + 0.0722 * bl;
}

function contrastRatioRgb(rgbA: [number, number, number], rgbB: [number, number, number]): number {
  const l1 = relativeLuminanceRgb(rgbA);
  const l2 = relativeLuminanceRgb(rgbB);
  const lighter = Math.max(l1, l2);
  const darker = Math.min(l1, l2);
  return (lighter + 0.05) / (darker + 0.05);
}

function contrastRatio(hexA: string, hexB: string): number {
  return contrastRatioRgb(hexToRgb(hexA), hexToRgb(hexB));
}

function compositeHexOverHexRgb(
  fgHex: string,
  alpha: number,
  backdropHex: string
): [number, number, number] {
  const fg = hexToRgb(fgHex);
  const bg = hexToRgb(backdropHex);
  return [
    fg[0] * alpha + bg[0] * (1 - alpha),
    fg[1] * alpha + bg[1] * (1 - alpha),
    fg[2] * alpha + bg[2] * (1 - alpha)
  ];
}

function compositeRgbaOverHex(rgba: string, backdropHex: string): string {
  const match = /^rgb\(\s*(\d+)\s+(\d+)\s+(\d+)\s*\/\s*([0-9.]+)\s*\)$/.exec(rgba.trim());
  if (!match) {
    throw new Error(`Expected modern rgb(r g b / a) color, got "${rgba}"`);
  }
  const fg: [number, number, number] = [Number(match[1]), Number(match[2]), Number(match[3])];
  const alpha = Number(match[4]);
  const bg = hexToRgb(backdropHex);
  const blended = fg.map((channel, i) => Math.round(channel * alpha + bg[i] * (1 - alpha)));
  return `#${blended.map((c) => c.toString(16).padStart(2, '0')).join('')}`;
}

function collectDecls(root: Container): {
  light: Record<string, string>;
  dark: Record<string, string>;
  nowPlaying: Record<string, string>;
  lightHighContrast: Record<string, string>;
  darkHighContrast: Record<string, string>;
  nowPlayingHighContrast: Record<string, string>;
} {
  const light: Record<string, string> = {};
  const dark: Record<string, string> = {};
  const nowPlaying: Record<string, string> = {};
  const lightHighContrast: Record<string, string> = {};
  const darkHighContrast: Record<string, string> = {};
  const nowPlayingHighContrast: Record<string, string> = {};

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
      if (atRule.name === 'media' && atRule.params.includes('prefers-contrast: more')) {
        atRule.each((child) => {
          if (child.type === 'rule' && child.selector === ':root') {
            recordRule(child, lightHighContrast);
          } else if (child.type === 'rule' && child.selector === '.dark') {
            recordRule(child, darkHighContrast);
          } else if (child.type === 'rule' && child.selector === '.dark.mh-np') {
            recordRule(child, nowPlayingHighContrast);
          }
        });
      }
    }
  });

  return {
    light,
    dark,
    nowPlaying: { ...dark, ...nowPlaying },
    lightHighContrast: { ...light, ...lightHighContrast },
    darkHighContrast: { ...dark, ...darkHighContrast },
    nowPlayingHighContrast: {
      ...dark,
      ...darkHighContrast,
      ...nowPlaying,
      ...nowPlayingHighContrast
    }
  };
}

const tokens = collectDecls(parse(appCss));

describe('semantic --control-border token contrast (WCAG 2.2 SC 1.4.11)', () => {
  it.each([
    ['light', tokens.light],
    ['dark', tokens.dark],
    ['light prefers-contrast: more', tokens.lightHighContrast],
    ['dark prefers-contrast: more', tokens.darkHighContrast]
  ])(
    'clears 3.0:1 against all page, card, popover, and sheet surfaces in %s mode',
    (_label, themeTokens) => {
      const border = themeTokens['--control-border'];

      for (const surface of [
        '--background',
        '--background-grouped',
        '--card',
        '--card-elevated',
        '--popover',
        '--sheet',
        '--sidebar'
      ]) {
        const surfaceColor = themeTokens[surface];
        expect(contrastRatio(border, surfaceColor)).toBeGreaterThanOrEqual(3.0);
      }
    }
  );

  it.each([
    ['light', tokens.light],
    ['dark', tokens.dark],
    ['light prefers-contrast: more', tokens.lightHighContrast],
    ['dark prefers-contrast: more', tokens.darkHighContrast]
  ])(
    'keeps --ring and --destructive-text focus indicators above 3.0:1 on popover and card in %s mode',
    (_label, themeTokens) => {
      for (const surface of ['--popover', '--card']) {
        expect(contrastRatio(themeTokens['--ring'], themeTokens[surface])).toBeGreaterThanOrEqual(
          5.66
        );
        expect(
          contrastRatio(themeTokens['--destructive-text'], themeTokens[surface])
        ).toBeGreaterThanOrEqual(4.94);
      }
    }
  );
});

describe('semantic --border-destructive and --ring-destructive contrast (WCAG 2.2 SC 1.4.11)', () => {
  it('keeps text on the --destructive fill readable in light and dark', () => {
    expect(
      contrastRatio(tokens.light['--destructive'], tokens.light['--destructive-foreground'])
    ).toBeGreaterThanOrEqual(5.38);
    expect(
      contrastRatio(tokens.dark['--destructive'], tokens.dark['--destructive-foreground'])
    ).toBeGreaterThanOrEqual(5.38);
  });

  it.each([
    ['light', tokens.light, 4.82],
    ['dark', tokens.dark, 4.94],
    ['light prefers-contrast: more', tokens.lightHighContrast, 7.35],
    ['dark prefers-contrast: more', tokens.darkHighContrast, 6.11]
  ])(
    'clears >= 3.0:1 for --border-destructive and --ring-destructive across all surfaces in %s mode',
    (_label, themeTokens, minExpected) => {
      const border = themeTokens['--border-destructive'];
      const ring = themeTokens['--ring-destructive'];

      for (const surface of ['--background', '--background-grouped', '--card', '--card-elevated']) {
        const surfaceColor = themeTokens[surface];
        expect(contrastRatio(border, surfaceColor)).toBeGreaterThanOrEqual(minExpected);
        expect(contrastRatio(ring, surfaceColor)).toBeGreaterThanOrEqual(minExpected);
        expect(contrastRatio(themeTokens['--ring'], surfaceColor)).toBeGreaterThanOrEqual(3.0);
      }
    }
  );

  it('clears >= 3.0:1 in Now Playing vibrancy mode against black and dim floor', () => {
    const border = tokens.nowPlaying['--border-destructive'];
    const ring = tokens.nowPlaying['--ring-destructive'];
    for (const surface of [tokens.nowPlaying['--background'], '#464646']) {
      expect(contrastRatio(border, surface)).toBeGreaterThanOrEqual(3.0);
      expect(contrastRatio(ring, surface)).toBeGreaterThanOrEqual(3.0);
      expect(contrastRatio(tokens.nowPlaying['--ring'], surface)).toBeGreaterThanOrEqual(3.0);
    }
  });
});

describe('semantic --slider-track token contrast (WCAG 2.2 SC 1.4.11)', () => {
  it('clears 3.0:1 across light surfaces, worst-case light glass, and active fill', () => {
    const track = tokens.light['--slider-track'];

    const worstLightGlass = compositeRgbaOverHex(tokens.light['--chrome'], '#000000');
    for (const surface of [
      tokens.light['--background'],
      tokens.light['--background-grouped'],
      tokens.light['--chrome-solid'],
      worstLightGlass
    ]) {
      expect(contrastRatio(track, surface)).toBeGreaterThanOrEqual(3.0);
    }
    expect(contrastRatio(tokens.light['--foreground'], track)).toBeGreaterThanOrEqual(3.0);
  });

  it('clears 3.0:1 across dark surfaces, worst-case dark glass, and active fill', () => {
    const track = tokens.dark['--slider-track'];

    const worstDarkGlass = compositeRgbaOverHex(tokens.dark['--chrome'], '#ffffff');
    for (const surface of [
      tokens.dark['--background'],
      tokens.dark['--chrome-solid'],
      tokens.dark['--card-elevated'],
      worstDarkGlass
    ]) {
      expect(contrastRatio(track, surface)).toBeGreaterThanOrEqual(3.0);
    }
    expect(contrastRatio(tokens.dark['--foreground'], track)).toBeGreaterThanOrEqual(3.0);
  });

  it('clears 3.0:1 across Now Playing surfaces, dim floor, and active fill', () => {
    const track = tokens.nowPlaying['--slider-track'];

    // 0.73 dim scrim over pure white produces rgb(69,69,69) (#454545); cover-dim ceiling is ~70 (#464646).
    for (const surface of [tokens.nowPlaying['--background'], '#454545', '#464646']) {
      expect(contrastRatio(track, surface)).toBeGreaterThanOrEqual(3.0);
    }
    expect(contrastRatio(tokens.nowPlaying['--foreground'], track)).toBeGreaterThanOrEqual(3.0);
  });

  it('lifts --slider-track contrast under prefers-contrast: more for all three themes', () => {
    const lightHc = tokens.lightHighContrast['--slider-track'];
    expect(contrastRatio(lightHc, tokens.lightHighContrast['--background'])).toBeGreaterThanOrEqual(
      6.0
    );
    expect(
      contrastRatio(lightHc, tokens.lightHighContrast['--chrome-solid'])
    ).toBeGreaterThanOrEqual(6.0);
    expect(contrastRatio(tokens.lightHighContrast['--foreground'], lightHc)).toBeGreaterThanOrEqual(
      3.0
    );

    const darkHc = tokens.darkHighContrast['--slider-track'];
    expect(contrastRatio(darkHc, tokens.darkHighContrast['--chrome-solid'])).toBeGreaterThanOrEqual(
      6.0
    );
    expect(
      contrastRatio(darkHc, tokens.darkHighContrast['--card-elevated'])
    ).toBeGreaterThanOrEqual(5.0);

    const npHc = tokens.nowPlayingHighContrast['--slider-track'];
    // 0.80 high-contrast dim scrim over pure white produces rgb(51,51,51) (#333333).
    expect(contrastRatio(npHc, '#333333')).toBeGreaterThanOrEqual(5.5);
    expect(contrastRatio(npHc, '#454545')).toBeGreaterThanOrEqual(4.3);
  });
});

describe('semantic --sheet-grabber token contrast (WCAG 2.2 SC 1.4.11)', () => {
  it('clears 3.0:1 across light, dark, and Now Playing sheet/backdrop surfaces', () => {
    const lightGrabber = tokens.light['--sheet-grabber'];
    for (const surface of [tokens.light['--sheet'], tokens.light['--card-elevated']]) {
      expect(contrastRatio(lightGrabber, surface)).toBeGreaterThanOrEqual(3.0);
    }

    const darkGrabber = tokens.dark['--sheet-grabber'];
    for (const surface of [tokens.dark['--sheet'], tokens.dark['--card-elevated']]) {
      expect(contrastRatio(darkGrabber, surface)).toBeGreaterThanOrEqual(3.0);
    }

    const npGrabber = tokens.nowPlaying['--sheet-grabber'];
    // 0.73 dim scrim over pure white produces rgb(69,69,69) (#454545); cover-dim ceiling is ~70 (#464646).
    for (const surface of [tokens.nowPlaying['--background'], '#454545', '#464646']) {
      expect(contrastRatio(npGrabber, surface)).toBeGreaterThanOrEqual(3.0);
    }
  });

  it('lifts --sheet-grabber contrast under prefers-contrast: more for all three themes', () => {
    const lightHc = tokens.lightHighContrast['--sheet-grabber'];
    for (const surface of [
      tokens.lightHighContrast['--sheet'],
      tokens.lightHighContrast['--card-elevated']
    ]) {
      expect(contrastRatio(lightHc, surface)).toBeGreaterThanOrEqual(3.0);
      expect(contrastRatio(lightHc, surface)).toBeGreaterThan(
        contrastRatio(tokens.light['--sheet-grabber'], surface)
      );
    }

    const darkHc = tokens.darkHighContrast['--sheet-grabber'];
    for (const surface of [
      tokens.darkHighContrast['--sheet'],
      tokens.darkHighContrast['--card-elevated']
    ]) {
      expect(contrastRatio(darkHc, surface)).toBeGreaterThanOrEqual(3.0);
      expect(contrastRatio(darkHc, surface)).toBeGreaterThan(
        contrastRatio(tokens.dark['--sheet-grabber'], surface)
      );
    }

    const npHc = tokens.nowPlayingHighContrast['--sheet-grabber'];
    // 0.80 high-contrast dim scrim over pure white produces rgb(51,51,51) (#333333).
    for (const surface of [
      tokens.nowPlayingHighContrast['--background'],
      '#333333',
      '#454545',
      '#464646'
    ]) {
      expect(contrastRatio(npHc, surface)).toBeGreaterThanOrEqual(3.0);
      expect(contrastRatio(npHc, surface)).toBeGreaterThan(
        contrastRatio(tokens.nowPlaying['--sheet-grabber'], surface)
      );
    }
  });
});

describe('semantic --status-matched and --status-failed token contrast (WCAG 2.2 SC 1.4.11)', () => {
  it.each([
    ['light', tokens.light, ['--background', '--background-grouped']],
    ['dark', tokens.dark, ['--background', '--card']],
    [
      'light prefers-contrast: more',
      tokens.lightHighContrast,
      ['--background', '--background-grouped']
    ],
    ['dark prefers-contrast: more', tokens.darkHighContrast, ['--background', '--card']]
  ])(
    'clears 3.0:1 against page, card, and composited --muted track surfaces in %s mode',
    (_label, themeTokens, surfaceKeys) => {
      const matched = themeTokens['--status-matched'];
      const failed = themeTokens['--status-failed'];

      const muted = themeTokens['--muted'];
      for (const surfaceKey of surfaceKeys) {
        const surface = themeTokens[surfaceKey];
        const mutedTrack = compositeRgbaOverHex(muted, surface);
        expect(contrastRatio(matched, surface)).toBeGreaterThanOrEqual(3.0);
        expect(contrastRatio(matched, mutedTrack)).toBeGreaterThanOrEqual(3.0);
        expect(contrastRatio(failed, surface)).toBeGreaterThanOrEqual(3.0);
        expect(contrastRatio(failed, mutedTrack)).toBeGreaterThanOrEqual(3.0);
      }
    }
  );
});

describe('semantic --segmented-thumb-border token contrast (WCAG 2.2 SC 1.4.11)', () => {
  it('clears 3.0:1 against composited track and thumb in light and light prefers-contrast: more', () => {
    const lightBorder = tokens.light['--segmented-thumb-border'];
    expect(contrastRatio(lightBorder, tokens.light['--segmented-thumb'])).toBeGreaterThanOrEqual(
      3.0
    );

    for (const surface of ['--background', '--background-grouped', '--card', '--card-elevated']) {
      const track = compositeRgbaOverHex(tokens.light['--muted'], tokens.light[surface]);
      expect(contrastRatio(lightBorder, track)).toBeGreaterThanOrEqual(3.0);
    }

    // Preserve WCAG 2.2 SC 1.4.3 text contrast (>= 4.5:1) on active thumb and muted track.
    expect(
      contrastRatio(tokens.light['--foreground'], tokens.light['--segmented-thumb'])
    ).toBeGreaterThanOrEqual(4.5);
    const lightGroupedTrack = compositeRgbaOverHex(
      tokens.light['--muted'],
      tokens.light['--background-grouped']
    );
    expect(
      contrastRatio(tokens.light['--muted-foreground'], lightGroupedTrack)
    ).toBeGreaterThanOrEqual(4.5);

    const lightHcBorder = tokens.lightHighContrast['--segmented-thumb-border'];
    expect(
      contrastRatio(lightHcBorder, tokens.lightHighContrast['--segmented-thumb'])
    ).toBeGreaterThanOrEqual(7.0);
    for (const surface of ['--background', '--background-grouped']) {
      const hcTrack = compositeRgbaOverHex(
        tokens.lightHighContrast['--muted'],
        tokens.lightHighContrast[surface]
      );
      expect(contrastRatio(lightHcBorder, hcTrack)).toBeGreaterThanOrEqual(5.0);
    }
  });

  it('clears 3.0:1 against composited track and thumb in dark and dark prefers-contrast: more', () => {
    const darkBorder = tokens.dark['--segmented-thumb-border'];
    expect(contrastRatio(darkBorder, tokens.dark['--segmented-thumb'])).toBeGreaterThanOrEqual(3.0);

    for (const surface of ['--background', '--card', '--card-elevated']) {
      const track = compositeRgbaOverHex(tokens.dark['--muted'], tokens.dark[surface]);
      expect(contrastRatio(darkBorder, track)).toBeGreaterThanOrEqual(3.0);
    }

    // Toggle variant="segmented" dark translucent fill (white/14) over dark track (white/8) on #2c2c2e.
    const toggleDarkTrack = compositeRgbaOverHex(
      'rgb(255 255 255 / 0.08)',
      tokens.dark['--card-elevated']
    );
    const toggleDarkThumb = compositeRgbaOverHex('rgb(255 255 255 / 0.14)', toggleDarkTrack);
    expect(contrastRatio(darkBorder, toggleDarkTrack)).toBeGreaterThanOrEqual(3.0);
    expect(contrastRatio(darkBorder, toggleDarkThumb)).toBeGreaterThanOrEqual(3.0);

    // Preserve WCAG 2.2 SC 1.4.3 text contrast (>= 4.5:1) on dark thumb and elevated muted track.
    expect(
      contrastRatio(tokens.dark['--foreground'], tokens.dark['--segmented-thumb'])
    ).toBeGreaterThanOrEqual(4.5);
    const darkElevatedTrack = compositeRgbaOverHex(
      tokens.dark['--muted'],
      tokens.dark['--card-elevated']
    );
    expect(
      contrastRatio(tokens.dark['--muted-foreground'], darkElevatedTrack)
    ).toBeGreaterThanOrEqual(4.5);

    const darkHcBorder = tokens.darkHighContrast['--segmented-thumb-border'];
    expect(
      contrastRatio(darkHcBorder, tokens.darkHighContrast['--segmented-thumb'])
    ).toBeGreaterThanOrEqual(4.5);
    for (const surface of ['--background', '--card', '--card-elevated']) {
      const hcTrack = compositeRgbaOverHex(
        tokens.darkHighContrast['--muted'],
        tokens.darkHighContrast[surface]
      );
      expect(contrastRatio(darkHcBorder, hcTrack)).toBeGreaterThanOrEqual(6.5);
    }
  });

  it('clears 3.0:1 against stacked track and thumb in Now Playing and Now Playing prefers-contrast: more', () => {
    const npBorder = tokens.nowPlaying['--segmented-thumb-border'];

    // Worst-case dim70 (#464646) and 0.73 dim scrim (#454545) floors.
    for (const dimFloor of ['#464646', '#454545']) {
      const track = compositeRgbaOverHex(tokens.nowPlaying['--muted'], dimFloor);
      const thumb = compositeRgbaOverHex(tokens.nowPlaying['--segmented-thumb'], track);
      expect(contrastRatio(npBorder, track)).toBeGreaterThanOrEqual(3.0);
      expect(contrastRatio(npBorder, thumb)).toBeGreaterThanOrEqual(3.0);
    }

    // Toggle variant="segmented" in Now Playing (white/14 over white/8 on dim70).
    const toggleNpTrack = compositeRgbaOverHex('rgb(255 255 255 / 0.08)', '#464646');
    const toggleNpThumb = compositeRgbaOverHex('rgb(255 255 255 / 0.14)', toggleNpTrack);
    expect(contrastRatio(npBorder, toggleNpTrack)).toBeGreaterThanOrEqual(3.0);
    expect(contrastRatio(npBorder, toggleNpThumb)).toBeGreaterThanOrEqual(3.0);

    const npHcBorder = tokens.nowPlayingHighContrast['--segmented-thumb-border'];
    // 0.80 high-contrast dim scrim over pure white produces rgb(51,51,51) (#333333).
    const npHcTrack = compositeRgbaOverHex(tokens.nowPlayingHighContrast['--muted'], '#333333');
    const npHcThumb = compositeRgbaOverHex(
      tokens.nowPlayingHighContrast['--segmented-thumb'],
      npHcTrack
    );
    expect(contrastRatio(npHcBorder, npHcTrack)).toBeGreaterThanOrEqual(3.0);
    expect(contrastRatio(npHcBorder, npHcThumb)).toBeGreaterThanOrEqual(3.0);
  });
});

describe('interactive primary and destructive tint contrast (WCAG 2.2 SC 1.4.3)', () => {
  it.each([
    ['light', tokens.light, ['--popover', '--background-grouped'], false],
    ['dark', tokens.dark, ['--popover', '--card', '--background'], true],
    [
      'light prefers-contrast: more',
      tokens.lightHighContrast,
      ['--popover', '--background-grouped'],
      false
    ],
    [
      'dark prefers-contrast: more',
      tokens.darkHighContrast,
      ['--popover', '--card', '--background'],
      true
    ]
  ] as const)(
    'clears >= 4.5:1 for all interactive tint states in %s mode',
    (_label, themeTokens, surfaceKeys, isDark) => {
      const primary = themeTokens['--primary'];
      const primaryFg = themeTokens['--primary-foreground'];
      const destructive = themeTokens['--destructive'];
      const destructiveText = themeTokens['--destructive-text'];

      expect(contrastRatio(primaryFg, primary)).toBeGreaterThanOrEqual(4.5);

      const destructiveRestAlpha = isDark ? 0.12 : 0.1;
      const destructiveHoverAlpha = isDark ? 0.18 : 0.15;
      const destructiveExpandedAlpha = 0.15;
      const dropdownFocusAlpha = isDark ? 0.2 : 0.1;

      for (const surfaceKey of surfaceKeys) {
        const surface = themeTokens[surfaceKey];
        expect(
          contrastRatioRgb(hexToRgb(primary), compositeHexOverHexRgb(primary, 0.12, surface))
        ).toBeGreaterThanOrEqual(4.5);
        expect(
          contrastRatioRgb(hexToRgb(primary), compositeHexOverHexRgb(primary, 0.18, surface))
        ).toBeGreaterThanOrEqual(4.5);
        expect(
          contrastRatioRgb(
            hexToRgb(destructiveText),
            compositeHexOverHexRgb(destructive, destructiveRestAlpha, surface)
          )
        ).toBeGreaterThanOrEqual(4.5);
        expect(
          contrastRatioRgb(
            hexToRgb(destructiveText),
            compositeHexOverHexRgb(destructive, destructiveExpandedAlpha, surface)
          )
        ).toBeGreaterThanOrEqual(4.5);
        expect(
          contrastRatioRgb(
            hexToRgb(destructiveText),
            compositeHexOverHexRgb(destructive, destructiveHoverAlpha, surface)
          )
        ).toBeGreaterThanOrEqual(4.5);
        expect(
          contrastRatioRgb(
            hexToRgb(destructiveText),
            compositeHexOverHexRgb(destructive, dropdownFocusAlpha, surface)
          )
        ).toBeGreaterThanOrEqual(4.5);
      }
    }
  );
});

const componentsDir = resolve(here, 'components');
const FORBIDDEN_CONTROL_BORDER_TOKENS = [
  { name: 'border-input', pattern: /\bborder-input\b/ },
  { name: 'border-muted-foreground/50', pattern: /\bborder-muted-foreground\/50\b/ }
] as const;

function collectProductionComponentFiles(dir: string): string[] {
  const files: string[] = [];
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const fullPath = join(dir, entry.name);
    if (entry.isDirectory()) {
      files.push(...collectProductionComponentFiles(fullPath));
    } else if (
      (entry.name.endsWith('.svelte') || entry.name.endsWith('.ts')) &&
      !entry.name.includes('.test.')
    ) {
      files.push(fullPath);
    }
  }
  return files;
}

describe('production component control border token discipline (WCAG 2.2 SC 1.4.11)', () => {
  it('forbids border-input and border-muted-foreground/50 in production component files', () => {
    const violations: string[] = [];
    for (const file of collectProductionComponentFiles(componentsDir)) {
      const source = readFileSync(file, 'utf8');
      const rel = relative(componentsDir, file);
      for (const { name, pattern } of FORBIDDEN_CONTROL_BORDER_TOKENS) {
        if (pattern.test(source)) {
          violations.push(`${rel}: uses forbidden low-contrast token "${name}"`);
        }
      }
    }
    expect(violations).toEqual([]);
  });

  it('backs shared form control and selection checkbox primitives with --control-border', () => {
    const selectionCheckbox = readFileSync(
      join(componentsDir, 'ui/selection-checkbox/selection-checkbox.svelte'),
      'utf8'
    );
    expect(selectionCheckbox).toContain('border-control-border');
    expect(selectionCheckbox).toContain('aria-hidden="true"');

    const nativeSelect = readFileSync(join(componentsDir, 'ui/native-select/index.ts'), 'utf8');
    expect(nativeSelect).toContain('bg-input');
    expect(nativeSelect).toContain('border-control-border');
    expect(nativeSelect).toContain('focus-ring');

    const inputPrimitive = readFileSync(join(componentsDir, 'ui/input/input.svelte'), 'utf8');
    expect(inputPrimitive).toContain('bg-input');
    expect(inputPrimitive).toContain('border-control-border');
    expect(inputPrimitive).toContain('focus-ring');
  });
});
