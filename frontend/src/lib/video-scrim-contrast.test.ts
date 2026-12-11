import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AtRule, type Container, type Rule } from 'postcss';
import { describe, expect, it } from 'vitest';
import { DIM_UNKNOWN } from './components/file-browser/now-playing/cover-dim';

const here = dirname(fileURLToPath(import.meta.url));
const srcDir = resolve(here, '..');
const appCss = readFileSync(resolve(srcDir, 'app.css'), 'utf8');
const videoBackdropSource = readFileSync(
  resolve(srcDir, 'lib/components/v2/VideoBackdrop.svelte'),
  'utf8'
);
const videoWatchTabSource = readFileSync(
  resolve(srcDir, 'lib/components/file-browser/VideoWatchTab.svelte'),
  'utf8'
);
const lyricsPanelSource = readFileSync(
  resolve(srcDir, 'lib/components/file-browser/LyricsPanel.svelte'),
  'utf8'
);
const songDetailHostSource = readFileSync(
  resolve(srcDir, 'lib/components/v2/SongDetailHost.svelte'),
  'utf8'
);
const sharePageSource = readFileSync(resolve(srcDir, 'routes/share/[token]/+page.svelte'), 'utf8');

function relativeLuminance(rgb: [number, number, number]): number {
  const [r, g, b] = rgb.map((c) => {
    const s = c / 255;
    return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrastOfWhiteAlphaOverScrim(
  fgAlpha: number,
  scrimAlpha: number,
  frameRgb: [number, number, number] = [255, 255, 255]
): number {
  const bg: [number, number, number] = [
    frameRgb[0] * (1 - scrimAlpha),
    frameRgb[1] * (1 - scrimAlpha),
    frameRgb[2] * (1 - scrimAlpha)
  ];
  const fg: [number, number, number] = [
    bg[0] + fgAlpha * (255 - bg[0]),
    bg[1] + fgAlpha * (255 - bg[1]),
    bg[2] + fgAlpha * (255 - bg[2])
  ];
  const [hi, lo] = [relativeLuminance(fg), relativeLuminance(bg)].sort((a, b) => b - a);
  return (hi + 0.05) / (lo + 0.05);
}

function parseWhiteAlpha(value: string): number {
  const match = /^rgb\(\s*255\s+255\s+255\s*\/\s*([\d.]+)\s*\)$/.exec(value.trim());
  if (!match) throw new Error(`Expected rgb(255 255 255 / alpha), got "${value}"`);
  return Number(match[1]);
}

function collectScrimRules(root: Container) {
  const npDefault: Record<string, string> = {};
  const npHighContrast: Record<string, string> = {};
  const npReducedTransparencyOrContrast: Record<string, string> = {};
  const rulesBySelector: Record<string, Record<string, string>> = {};
  const highContrastRulesBySelector: Record<string, Record<string, string>> = {};
  const forcedColorsRulesBySelector: Record<string, Record<string, string>> = {};

  const recordDecls = (rule: Rule, target: Record<string, string>) => {
    rule.walkDecls((decl) => {
      target[decl.prop] = decl.value.trim();
    });
  };

  root.each((node) => {
    if (node.type === 'rule') {
      if (node.selector === '.dark.mh-np') recordDecls(node, npDefault);
      rulesBySelector[node.selector] ??= {};
      recordDecls(node, rulesBySelector[node.selector]);
    } else if (node.type === 'atrule') {
      const atRule = node as AtRule;
      if (atRule.name !== 'media') return;
      const params = atRule.params;
      if (
        params.includes('prefers-contrast: more') &&
        params.includes('prefers-reduced-transparency: reduce')
      ) {
        atRule.each((child) => {
          if (child.type !== 'rule') return;
          if (child.selector === '.dark.mh-np') {
            recordDecls(child, npReducedTransparencyOrContrast);
          }
          highContrastRulesBySelector[child.selector] ??= {};
          recordDecls(child, highContrastRulesBySelector[child.selector]);
        });
      } else if (params.includes('prefers-contrast: more')) {
        atRule.each((child) => {
          if (child.type === 'rule' && child.selector === '.dark.mh-np') {
            recordDecls(child, npHighContrast);
          }
        });
      } else if (params.includes('forced-colors: active')) {
        atRule.each((child) => {
          if (child.type !== 'rule') return;
          forcedColorsRulesBySelector[child.selector] ??= {};
          recordDecls(child, forcedColorsRulesBySelector[child.selector]);
        });
      }
    }
  });

  return {
    npDefault,
    npHighContrast: { ...npDefault, ...npHighContrast, ...npReducedTransparencyOrContrast },
    npReducedTransparencyOrContrast,
    rulesBySelector,
    highContrastRulesBySelector,
    forcedColorsRulesBySelector
  };
}

const css = collectScrimRules(parse(appCss));

describe('shared video scrim contrast floor tokens (WCAG 2.2 SC 1.4.3 / 1.4.6)', () => {
  it('defines the default ambient and watch-mode scrim floor tokens in .dark.mh-np', () => {
    expect(Number(css.npDefault['--np-video-scrim-mid'])).toBe(DIM_UNKNOWN);
    expect(Number(css.npDefault['--np-video-scrim-edge'])).toBe(0.85);
    expect(Number(css.npDefault['--np-video-lyrics-scrim-floor'])).toBe(0.73);
    expect(Number(css.npDefault['--np-video-lyrics-scrim-bottom'])).toBe(0.88);
  });

  it('deepens both scrim floors under prefers-contrast: more and prefers-reduced-transparency: reduce', () => {
    expect(
      Number(css.npReducedTransparencyOrContrast['--np-video-scrim-mid'])
    ).toBeGreaterThanOrEqual(0.8);
    expect(
      Number(css.npReducedTransparencyOrContrast['--np-video-scrim-edge'])
    ).toBeGreaterThanOrEqual(0.85);
    expect(
      Number(css.npReducedTransparencyOrContrast['--np-video-lyrics-scrim-floor'])
    ).toBeGreaterThanOrEqual(0.88);
    expect(
      Number(css.npReducedTransparencyOrContrast['--np-video-lyrics-scrim-bottom'])
    ).toBeGreaterThanOrEqual(0.88);

    expect(css.highContrastRulesBySelector['.np-dim']?.background).toContain('0.8');
    expect(css.highContrastRulesBySelector['.mh-video-scrim']?.background).toContain('0.8');
    expect(css.highContrastRulesBySelector['.mh-video-lyrics-scrim']?.background).toContain('0.88');
  });

  it('keeps all Now Playing and theater lyric tones legible over a pure white video frame', () => {
    const midFloor = Number(css.npDefault['--np-video-scrim-mid']);
    const secondaryAlpha = parseWhiteAlpha(css.npDefault['--np-secondary']);
    const tertiaryAlpha = parseWhiteAlpha(css.npDefault['--np-tertiary']);

    expect(contrastOfWhiteAlphaOverScrim(1, midFloor)).toBeGreaterThanOrEqual(9.4);
    expect(contrastOfWhiteAlphaOverScrim(secondaryAlpha, midFloor)).toBeGreaterThanOrEqual(5.8);
    expect(contrastOfWhiteAlphaOverScrim(tertiaryAlpha, midFloor)).toBeGreaterThanOrEqual(4.6);
    // Inactive 28px bold theater lyrics (G145 requires 3:1; 0.55 over 0.73 clears 4.18:1).
    expect(contrastOfWhiteAlphaOverScrim(0.55, midFloor)).toBeGreaterThanOrEqual(4.18);

    // Under prefers-contrast: more, inactive theater lyrics rise to 0.70 over >= 0.80 scrim (> 6:1).
    const highContrastFloor = Number(css.npReducedTransparencyOrContrast['--np-video-scrim-mid']);
    expect(contrastOfWhiteAlphaOverScrim(0.7, highContrastFloor)).toBeGreaterThanOrEqual(6.0);
    // Primary white clears WCAG AAA (7:1) under high contrast / reduced transparency.
    expect(contrastOfWhiteAlphaOverScrim(1, highContrastFloor)).toBeGreaterThanOrEqual(12.0);
  });

  it('keeps watch-mode lyrics text and Retry button boundaries above WCAG thresholds over white frames', () => {
    const lyricsFloor = Number(css.npDefault['--np-video-lyrics-scrim-floor']);

    expect(contrastOfWhiteAlphaOverScrim(1, lyricsFloor)).toBeGreaterThanOrEqual(9.4);
    expect(contrastOfWhiteAlphaOverScrim(0.9, lyricsFloor)).toBeGreaterThanOrEqual(8.0);
    // Retry button border-white/60 clears 3:1 non-text contrast (SC 1.4.11) on both white and black frames.
    expect(contrastOfWhiteAlphaOverScrim(0.6, lyricsFloor, [255, 255, 255])).toBeGreaterThanOrEqual(
      3.0
    );
    expect(contrastOfWhiteAlphaOverScrim(0.6, lyricsFloor, [0, 0, 0])).toBeGreaterThanOrEqual(3.0);
  });

  it('keeps the soft top feather outside the lyrics box and preserves forced-colors support without backdrop-filter', () => {
    expect(css.rulesBySelector['.mh-video-scrim']?.['backdrop-filter']).toBeUndefined();
    expect(css.rulesBySelector['.mh-video-lyrics-scrim']?.['backdrop-filter']).toBeUndefined();
    expect(css.rulesBySelector['.mh-video-lyrics-scrim']?.background).not.toContain('transparent');
    expect(css.rulesBySelector['.mh-video-lyrics-scrim::before']?.bottom).toBe('100%');
    expect(css.rulesBySelector['.mh-video-lyrics-scrim::before']?.['pointer-events']).toBe('none');

    expect(css.forcedColorsRulesBySelector['.mh-video-lyrics-scrim']?.background).toBe('Canvas');
    expect(css.forcedColorsRulesBySelector['.mh-video-lyrics-scrim']?.color).toBe('CanvasText');
    expect(css.forcedColorsRulesBySelector['.mh-video-lyrics-scrim::before']?.display).toBe('none');
  });
});

describe('video scrim component wiring', () => {
  it('uses shared .mh-video-scrim and .np-dim classes in VideoBackdrop without via-black/45', () => {
    expect(videoBackdropSource).toContain(
      'class="mh-video-scrim pointer-events-none absolute inset-0"'
    );
    expect(videoBackdropSource).toContain('aria-hidden="true"');
    expect(videoBackdropSource).toContain('np-dim');
    expect(videoBackdropSource).not.toContain('via-black/45');
    expect(videoBackdropSource).not.toContain('backdrop-blur');
  });

  it('uses shared .mh-video-lyrics-scrim in VideoWatchTab instead of a transparent-fading gradient', () => {
    expect(videoWatchTabSource).toContain('mh-video-lyrics-scrim');
    expect(videoWatchTabSource).not.toContain('from-black/85 via-black/55 to-transparent');
  });

  it('raises inactive theater lyrics opacity under prefers-contrast: more in LyricsPanel', () => {
    expect(lyricsPanelSource).toContain('text-foreground/55 contrast-more:text-foreground/70');
  });

  it('inherits VideoBackdrop in both SongDetailHost and public share player with no duplicate overrides', () => {
    expect(songDetailHostSource).toContain('<VideoBackdrop');
    expect(sharePageSource).toContain('<VideoBackdrop');
    expect(songDetailHostSource).not.toContain('via-black/45');
    expect(sharePageSource).not.toContain('via-black/45');
  });
});
