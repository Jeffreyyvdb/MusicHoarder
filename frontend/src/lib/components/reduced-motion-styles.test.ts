import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';

function readFrontend(relativePath: string): string {
  return readFileSync(new URL(`../../${relativePath}`, import.meta.url), 'utf8');
}

function blockAfter(css: string, opener: string, fromIndex = 0): string {
  const openerIndex = css.indexOf(opener, fromIndex);
  expect(openerIndex, `${opener} is missing`).toBeGreaterThanOrEqual(0);
  const start = css.indexOf('{', openerIndex);
  let depth = 0;
  for (let i = start; i < css.length; i++) {
    if (css[i] === '{') depth += 1;
    else if (css[i] === '}' && --depth === 0) return css.slice(start + 1, i);
  }
  throw new Error(`${opener} never closes`);
}

describe('global reduced-motion clamp in app.css', () => {
  const appCss = readFrontend('app.css');
  const reducedBlock = blockAfter(appCss, '@media (prefers-reduced-motion: reduce)');

  it('clamps animation-iteration-count to 1 and does not revert spinners or pulses', () => {
    expect(reducedBlock).toMatch(/animation-duration:\s*0\.01ms\s*!important/);
    expect(reducedBlock).toMatch(/animation-iteration-count:\s*1\s*!important/);
    expect(reducedBlock).not.toContain('.animate-spin');
    expect(reducedBlock).not.toContain('.animate-pulse');
    expect(reducedBlock).not.toContain('[data-loading]');
    expect(reducedBlock).not.toContain('animation-duration: revert');
  });
});

describe('shared loaders and skeletons under reduced motion', () => {
  it('stops Spinner with a static reduced-opacity icon and preserves status semantics', () => {
    const spinner = readFrontend('lib/components/ui/spinner/spinner.svelte');
    expect(spinner).toContain("role = 'status'");
    expect(spinner).toContain("'aria-label': ariaLabel = 'Loading'");
    expect(spinner).toContain('motion-reduce:animate-none');
    expect(spinner).toContain('motion-reduce:opacity-65');
  });

  it('stops Sonner loadingIcon with a static reduced-opacity icon', () => {
    const sonner = readFrontend('lib/components/ui/sonner/sonner.svelte');
    expect(sonner).toContain('motion-reduce:animate-none');
    expect(sonner).toContain('motion-reduce:opacity-65');
  });

  it('stops Skeleton and inline pulsing placeholders under reduced motion', () => {
    const skeletonFiles = [
      'lib/components/ui/skeleton/skeleton.svelte',
      'routes/(app)/directories/+page.svelte',
      'lib/components/v2/ArtistDiscographyV2.svelte',
      'lib/components/v2/PageToolbarV2.svelte',
      'lib/components/file-browser/now-playing/NowPlayingInfo.svelte'
    ];
    for (const file of skeletonFiles) {
      const source = readFrontend(file);
      const pulseLines = source.split('\n').filter((line) => line.includes('animate-pulse'));
      expect(pulseLines.length, `${file} should contain skeleton pulse classes`).toBeGreaterThan(0);
      for (const line of pulseLines) {
        expect(line, `${file} pulse element missing motion-reduce:animate-none`).toContain(
          'motion-reduce:animate-none'
        );
      }
    }
  });
});

describe('ongoing status indicators (WCAG 2.2 SC 2.2.2)', () => {
  const appCss = readFrontend('app.css');

  it('replaces infinite pulsing dots in ImportPipelineDrawer and AlbumPage', () => {
    const drawer = readFrontend('lib/components/pipeline/ImportPipelineDrawer.svelte');
    const albumPage = readFrontend('lib/components/file-browser/AlbumPage.svelte');
    expect(drawer).not.toContain('animate-pulse');
    expect(drawer).toContain('Running');
    expect(albumPage).not.toContain('animate-pulse');
    expect(albumPage).toContain('Tracing how it got here…');
    expect(albumPage).toContain('Checking providers…');
  });

  it('keeps .mh-v2-pulse static or finite within 5s with a visible ring in app.css', () => {
    const pulseBlock = blockAfter(appCss, '.mh-v2-pulse {');
    expect(pulseBlock).not.toContain('infinite');
    expect(pulseBlock).toMatch(/box-shadow:\s*0\s+0\s+0\s+[1-9]\d*px/);
    const finiteAnim = pulseBlock.match(/animation:\s*[\w-]+\s+([\d.]+)s\b[^;]*\b(\d+)\s*;/);
    if (finiteAnim) {
      expect(Number(finiteAnim[1]) * Number(finiteAnim[2])).toBeLessThanOrEqual(5);
    }
  });

  it('renders a static working halo in StateDot.svelte without animate-pulse', () => {
    const stateDot = readFrontend('lib/components/background-work/StateDot.svelte');
    expect(stateDot).not.toContain('animate-pulse');
    expect(stateDot).toContain("state === 'working'");
    expect(stateDot).toContain('STATE_WORD[state]');
  });

  it('renders static download state icons in DownloadStateBadge.svelte without animate-spin or animate-pulse', () => {
    const badge = readFrontend('lib/components/v2/DownloadStateBadge.svelte');
    expect(badge).not.toContain('animate-spin');
    expect(badge).not.toContain('animate-pulse');
    expect(badge).toContain('ArrowDownToLine');
    expect(badge).toContain('WifiOff');
  });

  it('caps .mh-eq.is-playing animation to 5 seconds or less in app.css', () => {
    const eqBlock = blockAfter(appCss, '.mh-eq.is-playing > i {');
    expect(eqBlock).not.toContain('infinite');
    const match = eqBlock.match(/animation:\s*mh-eq\s+([\d.]+)s\s+ease-in-out\s+(\d+)/);
    expect(match, '.mh-eq.is-playing > i should declare a finite mh-eq animation').not.toBeNull();
    const totalSeconds = Number(match![1]) * Number(match![2]);
    expect(totalSeconds).toBeGreaterThan(0);
    expect(totalSeconds).toBeLessThanOrEqual(5);
  });
});

describe('hardware skin animations', () => {
  it('stops te-shimmer under reduced motion in hardware-extra.css', () => {
    const css = readFrontend('lib/hardware/skin/hardware-extra.css');
    const reduced = blockAfter(css, '@media (prefers-reduced-motion: reduce)');
    expect(reduced).toContain('[data-kit="skeleton-block"]');
    expect(reduced).toMatch(/animation:\s*none/);
  });

  it('stops spectrum and caps timer blink within 5s in devices.css', () => {
    const css = readFrontend('lib/hardware/skin/devices.css');
    const spectrum = blockAfter(css, '[data-spectrum]');
    const spectrumReduced = blockAfter(spectrum, '@media (prefers-reduced-motion: reduce)');
    expect(spectrumReduced).toMatch(/animation:\s*none/);

    expect(css).not.toMatch(/animation:\s*blink\b[^;]*infinite/);
    const blinkMatches = [...css.matchAll(/animation:\s*blink\s+([\d.]+)s\s+steps\(1\)\s+(\d+)/g)];
    expect(blinkMatches).toHaveLength(2);
    for (const match of blinkMatches) {
      const totalSeconds = Number(match[1]) * Number(match[2]);
      expect(totalSeconds).toBeLessThanOrEqual(5);
    }

    const wedge = blockAfter(css, '[data-timer-wedge]');
    expect(blockAfter(wedge, '@media (prefers-reduced-motion: reduce)')).toMatch(
      /animation:\s*none/
    );
    const lcd = blockAfter(css, '[data-timer-lcd]');
    expect(blockAfter(lcd, '@media (prefers-reduced-motion: reduce)')).toMatch(/animation:\s*none/);
  });

  it('stops code-blink under reduced motion in hardware-display.css', () => {
    const css = readFrontend('lib/hardware/skin/hardware-display.css');
    const reduced = blockAfter(css, '@media (prefers-reduced-motion: reduce)');
    expect(reduced).toContain('[data-kit="code-cursor"][data-idle]');
    expect(reduced).toMatch(/animation:\s*none/);
  });
});
