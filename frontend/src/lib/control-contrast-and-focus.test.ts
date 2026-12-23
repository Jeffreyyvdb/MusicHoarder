import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AtRule, type Container, type Rule } from 'postcss';
import { parse as parseSvelte } from 'svelte/compiler';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import Badge from './components/ui/badge/badge.svelte';
import Button from './components/ui/button/button.svelte';
import GroupedListRow from './components/ui/grouped-list/grouped-list-row.svelte';
import Input from './components/ui/input/input.svelte';
import InputGroup from './components/ui/input-group/input-group.svelte';
import SearchField from './components/ui/search-field/search-field.svelte';
import SegmentedControl from './components/ui/segmented-control/segmented-control.svelte';
import Switch from './components/ui/switch/switch.svelte';
import Textarea from './components/ui/textarea/textarea.svelte';
import Toggle from './components/ui/toggle/toggle.svelte';
import SectionTabsV2 from './components/v2/SectionTabsV2.svelte';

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

function relativeLuminance(hex: string): number {
  return relativeLuminanceRgb(hexToRgb(hex));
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
  theme: Record<string, string>;
} {
  const light: Record<string, string> = {};
  const dark: Record<string, string> = {};
  const nowPlaying: Record<string, string> = {};
  const lightHighContrast: Record<string, string> = {};
  const darkHighContrast: Record<string, string> = {};
  const nowPlayingHighContrast: Record<string, string> = {};
  const theme: Record<string, string> = {};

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
      } else if (atRule.name === 'media' && atRule.params.includes('prefers-contrast: more')) {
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
    },
    theme
  };
}

const tokens = collectDecls(parse(appCss));

describe('semantic --control-border token contrast (WCAG 2.2 SC 1.4.11)', () => {
  it('exposes --color-control-border in @theme inline', () => {
    expect(tokens.theme['--color-control-border']).toBe('var(--control-border)');
  });

  it.each([
    ['light', tokens.light],
    ['dark', tokens.dark],
    ['light prefers-contrast: more', tokens.lightHighContrast],
    ['dark prefers-contrast: more', tokens.darkHighContrast]
  ])(
    'clears 3.0:1 against all page, card, popover, and sheet surfaces in %s mode',
    (_label, themeTokens) => {
      const border = themeTokens['--control-border'];
      expect(border).toBeDefined();

      for (const surface of [
        '--background',
        '--background-grouped',
        '--card',
        '--card-elevated',
        '--popover',
        '--sheet'
      ]) {
        const surfaceColor = themeTokens[surface];
        expect(surfaceColor).toBeDefined();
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

  it('preserves decorative --border/--separator and translucent fill tokens', () => {
    expect(tokens.light['--border']).toBe('#e5e5ea');
    expect(tokens.light['--separator']).toBe('rgb(60 60 67 / 0.2)');
    expect(tokens.light['--input']).toBe('rgb(118 118 128 / 0.12)');
    expect(tokens.light['--switch-off']).toBe('rgb(120 120 128 / 0.16)');
    expect(tokens.light['--accent']).toBe('rgb(116 116 128 / 0.08)');
    expect(tokens.light['--muted']).toBe('rgb(118 118 128 / 0.12)');

    expect(tokens.dark['--border']).toBe('#2c2c2e');
    expect(tokens.dark['--separator']).toBe('rgb(84 84 88 / 0.45)');
    expect(tokens.dark['--input']).toBe('rgb(118 118 128 / 0.24)');
    expect(tokens.dark['--switch-off']).toBe('rgb(120 120 128 / 0.32)');
    expect(tokens.dark['--accent']).toBe('rgb(118 118 128 / 0.18)');
    expect(tokens.dark['--muted']).toBe('rgb(118 118 128 / 0.24)');
  });
});

describe('shared control primitives render semantic borders and focus rings', () => {
  it('applies border-control-border on Input, Textarea, InputGroup, and SearchField', () => {
    const input = render(Input, { props: { type: 'email' } }).body;
    expect(input).toContain('border-control-border');
    expect(input).toContain('focus-visible:border-ring');
    expect(input).toContain('aria-invalid:border-border-destructive');
    expect(input).not.toContain('border-transparent');

    const textarea = render(Textarea).body;
    expect(textarea).toContain('border-control-border');
    expect(textarea).toContain('focus-visible:border-ring');
    expect(textarea).toContain('aria-invalid:border-border-destructive');
    expect(textarea).not.toContain('border-transparent');

    const inputGroup = render(InputGroup).body;
    expect(inputGroup).toContain('border-control-border');
    expect(inputGroup).not.toContain('border-transparent');

    const searchField = render(SearchField, { props: { label: 'Search' } }).body;
    expect(searchField).toContain('border-control-border');
    expect(searchField).toContain('has-[input:focus-visible]:border-ring');
  });

  it('applies unchecked border-control-border and checked border-transparent on Switch', () => {
    const sw = render(Switch, { props: { checked: false } }).body;
    expect(sw).toContain('data-[state=unchecked]:border-control-border');
    expect(sw).toContain('data-[state=checked]:border-transparent');
    expect(sw).toContain('data-[state=checked]:bg-primary');
    expect(sw).not.toContain('contrast-more:data-[state=unchecked]:ring-1');
  });

  it('applies border-control-border and focus-ring on Button (bordered) and Toggle (outline)', () => {
    const borderBorderTokenRe = /(?:^|[\s"':])border-border(?=$|[\s"'])/;

    const borderedButton = render(Button, { props: { variant: 'bordered' } }).body;
    expect(borderedButton).toContain('border-control-border');
    expect(borderedButton).toContain('focus-ring');
    expect(borderedButton).not.toMatch(borderBorderTokenRe);
    expect(borderedButton).not.toContain('border-transparent');

    const borderedLink = render(Button, {
      props: { variant: 'bordered', href: '/pipeline' }
    }).body;
    expect(borderedLink).toContain('border-control-border');
    expect(borderedLink).toContain('focus-ring');
    expect(borderedLink).not.toMatch(borderBorderTokenRe);
    expect(borderedLink).not.toContain('border-transparent');

    const outlineToggle = render(Toggle, { props: { variant: 'outline' } }).body;
    expect(outlineToggle).toContain('border-control-border');
    expect(outlineToggle).toContain('focus-ring');
    expect(outlineToggle).not.toMatch(borderBorderTokenRe);
  });

  it('migrates all six feature outlined controls onto Button bordered without border-border on interactive controls', () => {
    const featureFiles = [
      'components/v2/FollowingV2.svelte',
      'components/v2/ArtistActionsV2.svelte',
      'components/v2/LibraryOverviewV2.svelte',
      'components/pipeline/PipelineStageCard.svelte',
      'components/v2/inbox/InboxTagReviewV2.svelte',
      'components/review/BeforeAfterView.svelte'
    ];

    const interactiveElements = new Set(['button', 'a']);
    const interactiveComponents = new Set(['Button', 'Popover.Trigger']);

    const collectClassStrings = (node: unknown, out: string[]): void => {
      if (Array.isArray(node)) {
        for (const item of node) collectClassStrings(item, out);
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
        collectClassStrings(value, out);
      }
    };

    const getStaticAttr = (attributes: unknown[], name: string): string | null => {
      for (const attr of attributes) {
        if (!attr || typeof attr !== 'object') continue;
        const a = attr as Record<string, unknown>;
        if (a.type !== 'Attribute' || a.name !== name) continue;
        const parts: string[] = [];
        collectClassStrings(a.value, parts);
        return parts.join(' ');
      }
      return null;
    };

    for (const rel of featureFiles) {
      const src = readFileSync(resolve(here, rel), 'utf8');
      const ast = parseSvelte(src, { modern: true });
      let borderedButtonCount = 0;
      const offendingControls: string[] = [];

      const visit = (node: unknown): void => {
        if (Array.isArray(node)) {
          for (const item of node) visit(item);
          return;
        }
        if (!node || typeof node !== 'object') return;
        const record = node as Record<string, unknown>;
        const nodeType = record.type;
        const nodeName = typeof record.name === 'string' ? record.name : '';

        if (
          (nodeType === 'RegularElement' && interactiveElements.has(nodeName)) ||
          (nodeType === 'Component' && interactiveComponents.has(nodeName))
        ) {
          const attrs = Array.isArray(record.attributes) ? record.attributes : [];
          if (
            nodeType === 'Component' &&
            nodeName === 'Button' &&
            getStaticAttr(attrs, 'variant')?.trim() === 'bordered'
          ) {
            borderedButtonCount += 1;
          }
          const classText = getStaticAttr(attrs, 'class') ?? '';
          if (/(?:^|[\s:])border-border(?=$|\s)/.test(classText)) {
            offendingControls.push(`${rel}: <${nodeName}> has border-border (${classText})`);
          }
        }

        for (const [key, value] of Object.entries(record)) {
          if (key === 'metadata' || key === 'parent') continue;
          visit(value);
        }
      };

      visit(ast.fragment);

      expect(borderedButtonCount, `${rel} should use <Button variant="bordered">`).toBeGreaterThan(
        0
      );
      expect(offendingControls).toEqual([]);
    }
  });

  it('applies 2px inset focus rings on DropdownMenu and Command item primitives', () => {
    const menuFiles = [
      'components/ui/dropdown-menu/dropdown-menu-item.svelte',
      'components/ui/dropdown-menu/dropdown-menu-checkbox-item.svelte',
      'components/ui/dropdown-menu/dropdown-menu-radio-item.svelte',
      'components/ui/dropdown-menu/dropdown-menu-sub-trigger.svelte'
    ];
    for (const rel of menuFiles) {
      const src = readFileSync(resolve(here, rel), 'utf8');
      expect(src).toContain('focus-visible:ring-2');
      expect(src).toContain('focus-visible:ring-inset');
      expect(src).toContain('focus-visible:ring-ring');
    }

    const menuItemSrc = readFileSync(
      resolve(here, 'components/ui/dropdown-menu/dropdown-menu-item.svelte'),
      'utf8'
    );
    expect(menuItemSrc).toContain('data-[variant=destructive]:focus-visible:ring-destructive-text');

    const commandLinkSrc = readFileSync(
      resolve(here, 'components/ui/command/command-link-item.svelte'),
      'utf8'
    );
    expect(commandLinkSrc).toContain('aria-selected:ring-2');
    expect(commandLinkSrc).toContain('aria-selected:ring-inset');
    expect(commandLinkSrc).toContain('aria-selected:ring-ring');

    const commandItemSrc = readFileSync(
      resolve(here, 'components/ui/command/command-item.svelte'),
      'utf8'
    );
    expect(commandItemSrc).toContain('data-selected:ring-2');
    expect(commandItemSrc).toContain('data-selected:ring-inset');
    expect(commandItemSrc).toContain('data-selected:ring-ring');
  });

  it('renders solid border-border-destructive and ring-ring-destructive without translucent aria-invalid modifiers across all eight UI primitives', () => {
    const translucentAriaInvalidRe = /aria-invalid[^\s"']*:(?:border|ring)-[^\s"']*\/[\d[]/;

    const input = render(Input, { props: { type: 'email', 'aria-invalid': true } }).body;
    expect(input).toContain('aria-invalid:border-border-destructive');
    expect(input).toContain('aria-invalid:ring-ring-destructive');
    expect(input).toContain('focus-ring');
    expect(input).toContain('focus-visible:border-ring');
    expect(input).not.toMatch(translucentAriaInvalidRe);

    const textarea = render(Textarea, { props: { 'aria-invalid': true } }).body;
    expect(textarea).toContain('aria-invalid:border-border-destructive');
    expect(textarea).toContain('aria-invalid:ring-ring-destructive');
    expect(textarea).toContain('focus-ring');
    expect(textarea).toContain('focus-visible:border-ring');
    expect(textarea).not.toMatch(translucentAriaInvalidRe);

    const sw = render(Switch, { props: { checked: false, 'aria-invalid': true } }).body;
    expect(sw).toContain('aria-invalid:border-border-destructive!');
    expect(sw).toContain('aria-invalid:ring-ring-destructive');
    expect(sw).toContain('focus-ring');
    expect(sw).not.toMatch(translucentAriaInvalidRe);

    const button = render(Button, { props: { 'aria-invalid': true } }).body;
    expect(button).toContain('aria-invalid:border-border-destructive');
    expect(button).toContain('aria-invalid:ring-ring-destructive');
    expect(button).toContain('focus-ring');
    expect(button).not.toMatch(translucentAriaInvalidRe);

    const inputGroup = render(InputGroup).body;
    expect(inputGroup).toContain('has-[[data-slot][aria-invalid=true]]:border-border-destructive');
    expect(inputGroup).toContain('has-[[data-slot][aria-invalid=true]]:ring-ring-destructive');
    expect(inputGroup).toContain('has-[[data-slot=input-group-control]:focus-visible]:border-ring');
    expect(inputGroup).not.toMatch(translucentAriaInvalidRe);

    const badge = render(Badge, { props: { 'aria-invalid': true } }).body;
    expect(badge).toContain('aria-invalid:border-border-destructive');
    expect(badge).toContain('aria-invalid:ring-ring-destructive');
    expect(badge).toContain('focus-ring');
    expect(badge).not.toMatch(translucentAriaInvalidRe);

    const toggle = render(Toggle, { props: { 'aria-invalid': true } }).body;
    expect(toggle).toContain('aria-invalid:border-border-destructive');
    expect(toggle).toContain('aria-invalid:ring-ring-destructive');
    expect(toggle).toContain('focus-ring');
    expect(toggle).not.toMatch(translucentAriaInvalidRe);

    const groupedRow = render(GroupedListRow, { props: { label: 'Server' } }).body.replaceAll(
      '&quot;',
      '"'
    );
    expect(groupedRow).toContain(
      'has-[:is(input,textarea)[aria-invalid="true"]]:ring-ring-destructive'
    );
    expect(groupedRow).toContain(
      'has-[:is(input,textarea)[aria-invalid="true"]:focus-visible]:ring-ring'
    );
    expect(groupedRow).not.toMatch(translucentAriaInvalidRe);
  });

  it('keeps default Input borders in EditTrackSheet and semantic option borders and focus-ring in WishlistSourcePickerSheet', () => {
    // 1. EditTrackSheet.svelte: all 8 tag <Input> controls keep Input's default border-control-border
    {
      const rel = 'components/v2/EditTrackSheet.svelte';
      const src = readFileSync(resolve(here, rel), 'utf8');
      const ast = parseSvelte(src, { modern: true });
      const inputClasses: string[] = [];

      const walk = (node: unknown): void => {
        if (Array.isArray(node)) {
          for (const item of node) walk(item);
          return;
        }
        if (!node || typeof node !== 'object') return;
        const record = node as Record<string, unknown>;
        if (record.type === 'Component' && record.name === 'Input') {
          const attrs = Array.isArray(record.attributes) ? record.attributes : [];
          inputClasses.push(readStaticAttr(attrs, 'class') ?? '');
        }
        for (const [key, value] of Object.entries(record)) {
          if (key === 'metadata' || key === 'parent') continue;
          walk(value);
        }
      };

      walk(ast.fragment);
      expect(inputClasses, `${rel} should render 8 tag <Input> controls`).toHaveLength(8);
      for (const cls of inputClasses) {
        expect(hasToken(cls, 'border-transparent')).toBe(false);
        expect(hasToken(cls, 'border-border')).toBe(false);
      }
    }

    // 2. WishlistSourcePickerSheet.svelte: candidate <li> card uses border-control-border, border-primary, and forced-colors, while the selection <button> uses focus-ring
    {
      const rel = 'components/v2/WishlistSourcePickerSheet.svelte';
      const src = readFileSync(resolve(here, rel), 'utf8');
      const ast = parseSvelte(src, { modern: true });
      const cardClasses: string[] = [];
      const selectButtonClasses: string[] = [];

      const walk = (node: unknown): void => {
        if (Array.isArray(node)) {
          for (const item of node) walk(item);
          return;
        }
        if (!node || typeof node !== 'object') return;
        const record = node as Record<string, unknown>;
        if (record.type === 'RegularElement' && record.name === 'li') {
          const attrs = Array.isArray(record.attributes) ? record.attributes : [];
          cardClasses.push(readStaticAttr(attrs, 'class') ?? '');
        }
        if (record.type === 'RegularElement' && record.name === 'button') {
          const attrs = Array.isArray(record.attributes) ? record.attributes : [];
          const hasAriaPressed = attrs.some(
            (attr) =>
              attr &&
              typeof attr === 'object' &&
              (attr as Record<string, unknown>).type === 'Attribute' &&
              (attr as Record<string, unknown>).name === 'aria-pressed'
          );
          if (hasAriaPressed) {
            selectButtonClasses.push(readStaticAttr(attrs, 'class') ?? '');
          }
        }
        for (const [key, value] of Object.entries(record)) {
          if (key === 'metadata' || key === 'parent') continue;
          walk(value);
        }
      };

      walk(ast.fragment);
      expect(cardClasses, `${rel} should render candidate <li> card`).toHaveLength(1);
      const cardCls = cardClasses[0];
      expect(hasToken(cardCls, 'border-control-border')).toBe(true);
      expect(hasToken(cardCls, 'border-primary')).toBe(true);
      expect(hasToken(cardCls, 'forced-colors:border-2')).toBe(true);
      expect(hasToken(cardCls, 'forced-colors:border-[Highlight]')).toBe(true);
      expect(hasToken(cardCls, 'border-border')).toBe(false);
      expect(hasToken(cardCls, 'border-primary/50')).toBe(false);
      expect(hasToken(cardCls, 'ring-primary/30')).toBe(false);
      expect(cardCls).not.toMatch(/ring-primary\//);

      expect(selectButtonClasses, `${rel} should render candidate selection <button>`).toHaveLength(
        1
      );
      const buttonCls = selectButtonClasses[0];
      expect(hasToken(buttonCls, 'focus-ring')).toBe(true);
      expect(hasToken(buttonCls, 'focus-visible:outline-hidden')).toBe(false);
      expect(hasToken(buttonCls, 'ring-primary/30')).toBe(false);
      expect(buttonCls).not.toMatch(/ring-primary\//);
    }
  });
});

describe('semantic --border-destructive and --ring-destructive contrast (WCAG 2.2 SC 1.4.11)', () => {
  it('exposes --color-border-destructive and --color-ring-destructive in @theme inline', () => {
    expect(tokens.theme['--color-border-destructive']).toBe('var(--border-destructive)');
    expect(tokens.theme['--color-ring-destructive']).toBe('var(--ring-destructive)');
  });

  it('defines --border-destructive across all themes while keeping --destructive fill at #cc272e', () => {
    expect(tokens.light['--border-destructive']).toBe('#cc272e');
    expect(tokens.dark['--border-destructive']).toBe('#ff6961');
    expect(tokens.lightHighContrast['--border-destructive']).toBe('#9f0f1a');
    expect(tokens.darkHighContrast['--border-destructive']).toBe('#ff8a82');
    expect(tokens.nowPlaying['--border-destructive']).toBe('#ffc2be');

    expect(tokens.light['--destructive']).toBe('#cc272e');
    expect(tokens.dark['--destructive']).toBe('#cc272e');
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
      expect(border).toBeDefined();
      expect(ring).toBeDefined();

      for (const surface of ['--background', '--background-grouped', '--card', '--card-elevated']) {
        const surfaceColor = themeTokens[surface];
        expect(surfaceColor).toBeDefined();
        expect(contrastRatio(border, surfaceColor)).toBeGreaterThanOrEqual(3.0);
        expect(contrastRatio(border, surfaceColor)).toBeGreaterThanOrEqual(minExpected);
        expect(contrastRatio(ring, surfaceColor)).toBeGreaterThanOrEqual(3.0);
        expect(contrastRatio(ring, surfaceColor)).toBeGreaterThanOrEqual(minExpected);
      }
    }
  );

  it('clears >= 3.0:1 in Now Playing vibrancy mode against black and dim floor', () => {
    const border = tokens.nowPlaying['--border-destructive'];
    const ring = tokens.nowPlaying['--ring-destructive'];
    for (const surface of [tokens.nowPlaying['--background'], '#464646']) {
      expect(contrastRatio(border, surface)).toBeGreaterThanOrEqual(3.0);
      expect(contrastRatio(ring, surface)).toBeGreaterThanOrEqual(3.0);
    }
  });
});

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

describe('semantic --slider-track token contrast (WCAG 2.2 SC 1.4.11)', () => {
  it('exposes --color-slider-track in @theme inline', () => {
    expect(tokens.theme['--color-slider-track']).toBe('var(--slider-track)');
  });

  it('clears 3.0:1 across light surfaces, worst-case light glass, and active fill', () => {
    const track = tokens.light['--slider-track'];
    expect(track).toBe('#76767a');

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
    expect(track).toBe('#8e8e93');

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
    expect(track).toBe('#929297');

    // 0.73 dim scrim over pure white produces rgb(69,69,69) (#454545); cover-dim ceiling is ~70 (#464646).
    for (const surface of [tokens.nowPlaying['--background'], '#454545', '#464646']) {
      expect(contrastRatio(track, surface)).toBeGreaterThanOrEqual(3.0);
    }
    expect(contrastRatio(tokens.nowPlaying['--foreground'], track)).toBeGreaterThanOrEqual(3.0);
  });

  it('lifts --slider-track contrast under prefers-contrast: more for all three themes', () => {
    const lightHc = tokens.lightHighContrast['--slider-track'];
    expect(lightHc).toBe('#5f5f64');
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
    expect(darkHc).toBe('#a1a1a6');
    expect(contrastRatio(darkHc, tokens.darkHighContrast['--chrome-solid'])).toBeGreaterThanOrEqual(
      6.0
    );
    expect(
      contrastRatio(darkHc, tokens.darkHighContrast['--card-elevated'])
    ).toBeGreaterThanOrEqual(5.0);

    const npHc = tokens.nowPlayingHighContrast['--slider-track'];
    expect(npHc).toBe('#aeaeb2');
    // 0.80 high-contrast dim scrim over pure white produces rgb(51,51,51) (#333333).
    expect(contrastRatio(npHc, '#333333')).toBeGreaterThanOrEqual(5.5);
    expect(contrastRatio(npHc, '#454545')).toBeGreaterThanOrEqual(4.3);
  });

  it('renders bg-slider-track, forced-colors borders, bg-foreground fills, and resting thumbs across all four audio sliders', () => {
    const sliderFiles: Array<{ rel: string; expectedSliders: number; requireSlideGuard: boolean }> =
      [
        { rel: 'components/MiniPlayer.svelte', expectedSliders: 2, requireSlideGuard: false },
        {
          rel: 'components/file-browser/Scrubber.svelte',
          expectedSliders: 1,
          requireSlideGuard: false
        },
        {
          rel: 'components/file-browser/now-playing/VolumeControl.svelte',
          expectedSliders: 1,
          requireSlideGuard: true
        }
      ];

    for (const { rel, expectedSliders, requireSlideGuard } of sliderFiles) {
      const src = readFileSync(resolve(here, rel), 'utf8');
      const ast = parseSvelte(src, { modern: true });
      const sliders: Record<string, unknown>[] = [];

      const findSliders = (node: unknown): void => {
        if (Array.isArray(node)) {
          for (const item of node) findSliders(item);
          return;
        }
        if (!node || typeof node !== 'object') return;
        const record = node as Record<string, unknown>;
        if (record.type === 'RegularElement') {
          const attrs = Array.isArray(record.attributes) ? record.attributes : [];
          if (readStaticAttr(attrs, 'role')?.trim() === 'slider') {
            sliders.push(record);
            return;
          }
        }
        for (const [key, value] of Object.entries(record)) {
          if (key === 'metadata' || key === 'parent') continue;
          findSliders(value);
        }
      };

      findSliders(ast.fragment);
      expect(sliders.length, `${rel} slider count`).toBe(expectedSliders);

      for (const slider of sliders) {
        const descendants: Array<{
          el: Record<string, unknown>;
          insideSlideIf: boolean;
        }> = [];

        const walkSlider = (node: unknown, insideSlideIf: boolean): void => {
          if (Array.isArray(node)) {
            for (const item of node) walkSlider(item, insideSlideIf);
            return;
          }
          if (!node || typeof node !== 'object') return;
          const record = node as Record<string, unknown>;
          if (record.type === 'IfBlock') {
            const test = record.test as Record<string, unknown> | undefined;
            const isSlideGuard =
              test?.type === 'BinaryExpression' &&
              (test.operator === '===' || test.operator === '==') &&
              (test.left as Record<string, unknown> | undefined)?.name === 'feel' &&
              (test.right as Record<string, unknown> | undefined)?.value === 'slide';
            walkSlider(record.consequent, insideSlideIf || isSlideGuard);
            walkSlider(record.alternate, insideSlideIf);
            return;
          }
          if (record.type === 'RegularElement') {
            descendants.push({ el: record, insideSlideIf });
          }
          for (const [key, value] of Object.entries(record)) {
            if (key === 'metadata' || key === 'parent') continue;
            walkSlider(value, insideSlideIf);
          }
        };

        walkSlider(slider.fragment, false);

        const trackEl = descendants.find(({ el }) => {
          const attrs = Array.isArray(el.attributes) ? el.attributes : [];
          const cls = readStaticAttr(attrs, 'class') ?? '';
          return hasToken(cls, 'bg-slider-track');
        });
        expect(trackEl, `${rel} track should use bg-slider-track`).toBeDefined();

        const trackCls =
          readStaticAttr(
            Array.isArray(trackEl?.el.attributes) ? trackEl.el.attributes : [],
            'class'
          ) ?? '';
        expect(hasToken(trackCls, 'forced-colors:border')).toBe(true);
        expect(hasToken(trackCls, 'forced-colors:border-[CanvasText]')).toBe(true);
        expect(trackCls).not.toMatch(/bg-foreground\/(15|20|25)/);

        const fillEl = descendants.find(({ el }) => {
          const attrs = Array.isArray(el.attributes) ? el.attributes : [];
          const cls = readStaticAttr(attrs, 'class') ?? '';
          return hasToken(cls, 'bg-foreground') && hasToken(cls, 'origin-left');
        });
        expect(fillEl, `${rel} active fill should use bg-foreground`).toBeDefined();
        const fillCls =
          readStaticAttr(
            Array.isArray(fillEl?.el.attributes) ? fillEl.el.attributes : [],
            'class'
          ) ?? '';
        expect(fillCls).not.toMatch(/bg-foreground\/(45|55)/);

        const thumbEl = descendants.find(({ el }) => {
          const attrs = Array.isArray(el.attributes) ? el.attributes : [];
          const cls = readStaticAttr(attrs, 'class') ?? '';
          return (
            hasToken(cls, 'bg-white') && hasToken(cls, 'border') && hasToken(cls, 'border-ring')
          );
        });
        expect(
          thumbEl,
          `${rel} resting thumb should render border border-ring bg-white`
        ).toBeDefined();
        const thumbAttrs = Array.isArray(thumbEl?.el.attributes) ? thumbEl.el.attributes : [];
        const thumbCls = readStaticAttr(thumbAttrs, 'class') ?? '';
        expect(hasToken(thumbCls, 'opacity-0')).toBe(false);
        expect(readStaticAttr(thumbAttrs, 'aria-hidden')?.trim()).toBe('true');

        if (requireSlideGuard) {
          expect(
            thumbEl?.insideSlideIf,
            `${rel} thumb must be guarded by {#if feel === 'slide'} for hardware FlatKnob compatibility`
          ).toBe(true);
        }
      }
    }
  });
});

describe('semantic --sheet-grabber token contrast (WCAG 2.2 SC 1.4.11)', () => {
  it('exposes --color-sheet-grabber in @theme inline', () => {
    expect(tokens.theme['--color-sheet-grabber']).toBe('var(--sheet-grabber)');
  });

  it('clears 3.0:1 across light, dark, and Now Playing sheet/backdrop surfaces', () => {
    const lightGrabber = tokens.light['--sheet-grabber'];
    expect(lightGrabber).toBe('#76767a');
    for (const surface of [tokens.light['--sheet'], tokens.light['--card-elevated']]) {
      expect(contrastRatio(lightGrabber, surface)).toBeGreaterThanOrEqual(3.0);
    }

    const darkGrabber = tokens.dark['--sheet-grabber'];
    expect(darkGrabber).toBe('#8e8e93');
    for (const surface of [tokens.dark['--sheet'], tokens.dark['--card-elevated']]) {
      expect(contrastRatio(darkGrabber, surface)).toBeGreaterThanOrEqual(3.0);
    }

    const npGrabber = tokens.nowPlaying['--sheet-grabber'];
    expect(npGrabber).toBe('#a1a1a6');
    // 0.73 dim scrim over pure white produces rgb(69,69,69) (#454545); cover-dim ceiling is ~70 (#464646).
    for (const surface of [tokens.nowPlaying['--background'], '#454545', '#464646']) {
      expect(contrastRatio(npGrabber, surface)).toBeGreaterThanOrEqual(3.0);
    }
  });

  it('lifts --sheet-grabber contrast under prefers-contrast: more for all three themes', () => {
    const lightHc = tokens.lightHighContrast['--sheet-grabber'];
    expect(lightHc).toBe('#5f5f64');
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
    expect(darkHc).toBe('#a1a1a6');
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
    expect(npHc).toBe('#b5b5ba');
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

  it('renders bg-sheet-grabber with forced-colors fallback and no translucent grabber fills in BottomSheet and NowPlayingLayout', () => {
    const grabberChecks: Array<{
      rel: string;
      matchContainer: (record: Record<string, unknown>) => boolean;
    }> = [
      {
        rel: 'components/ui/bottom-sheet/bottom-sheet.svelte',
        matchContainer: (record) => {
          if (record.type !== 'Component' || record.name !== 'DialogPrimitive.Close') return false;
          const attrs = Array.isArray(record.attributes) ? record.attributes : [];
          return (readStaticAttr(attrs, 'style') ?? '').includes('--grab-up');
        }
      },
      {
        rel: 'components/file-browser/now-playing/NowPlayingLayout.svelte',
        matchContainer: (record) => {
          if (record.type !== 'RegularElement' || record.name !== 'button') return false;
          const attrs = Array.isArray(record.attributes) ? record.attributes : [];
          return hasToken(readStaticAttr(attrs, 'class') ?? '', 'np-grabber');
        }
      }
    ];

    for (const { rel, matchContainer } of grabberChecks) {
      const src = readFileSync(resolve(here, rel), 'utf8');
      const ast = parseSvelte(src, { modern: true });
      const containers: Record<string, unknown>[] = [];

      const findContainers = (node: unknown): void => {
        if (Array.isArray(node)) {
          for (const item of node) findContainers(item);
          return;
        }
        if (!node || typeof node !== 'object') return;
        const record = node as Record<string, unknown>;
        if (matchContainer(record)) {
          containers.push(record);
          return;
        }
        for (const [key, value] of Object.entries(record)) {
          if (key === 'metadata' || key === 'parent') continue;
          findContainers(value);
        }
      };

      findContainers(ast.fragment);
      expect(containers.length, `${rel} grabber container count`).toBe(1);

      const pillClasses: string[] = [];
      const findSpans = (node: unknown): void => {
        if (Array.isArray(node)) {
          for (const item of node) findSpans(item);
          return;
        }
        if (!node || typeof node !== 'object') return;
        const record = node as Record<string, unknown>;
        if (record.type === 'RegularElement' && record.name === 'span') {
          const attrs = Array.isArray(record.attributes) ? record.attributes : [];
          const cls = readStaticAttr(attrs, 'class') ?? '';
          if (hasToken(cls, 'rounded-full')) {
            pillClasses.push(cls);
          }
        }
        for (const [key, value] of Object.entries(record)) {
          if (key === 'metadata' || key === 'parent') continue;
          findSpans(value);
        }
      };

      findSpans(containers[0].fragment);
      expect(pillClasses.length, `${rel} grabber pill span`).toBe(1);

      const pillCls = pillClasses[0];
      expect(hasToken(pillCls, 'bg-sheet-grabber')).toBe(true);
      expect(hasToken(pillCls, 'forced-colors:bg-[CanvasText]')).toBe(true);
      expect(pillCls).not.toMatch(/bg-(muted-foreground|foreground|sheet-grabber)\//);
    }
  });
});

describe('semantic --status-matched and --status-failed token contrast (WCAG 2.2 SC 1.4.11)', () => {
  it('exposes --color-status-matched and --color-status-failed in @theme inline and preserves --destructive', () => {
    expect(tokens.theme['--color-status-matched']).toBe('var(--status-matched)');
    expect(tokens.theme['--color-status-failed']).toBe('var(--status-failed)');
    expect(tokens.light['--destructive']).toBe('#cc272e');
    expect(tokens.dark['--destructive']).toBe('#cc272e');
  });

  it.each([
    ['light', tokens.light, '#0f766e', '#cc272e', ['--background', '--background-grouped']],
    ['dark', tokens.dark, '#38b28a', '#ff6961', ['--background', '--card']],
    [
      'light prefers-contrast: more',
      tokens.lightHighContrast,
      '#0d5f59',
      '#9f0f1a',
      ['--background', '--background-grouped']
    ],
    [
      'dark prefers-contrast: more',
      tokens.darkHighContrast,
      '#4dc49c',
      '#ff8a82',
      ['--background', '--card']
    ]
  ])(
    'clears 3.0:1 against page, card, and composited --muted track surfaces in %s mode',
    (_label, themeTokens, expectedMatched, expectedFailed, surfaceKeys) => {
      const matched = themeTokens['--status-matched'];
      const failed = themeTokens['--status-failed'];
      expect(matched).toBe(expectedMatched);
      expect(failed).toBe(expectedFailed);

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

  it('uses opaque semantic status tokens without translucent fills across directory components', () => {
    // 1. DirectoryTreeRow.svelte: stacked bar track + segments + failed dot
    {
      const rel = 'components/directories/DirectoryTreeRow.svelte';
      const src = readFileSync(resolve(here, rel), 'utf8');
      const ast = parseSvelte(src, { modern: true });
      const allClasses: string[] = [];
      let foundBar = false;
      let barHasMatched = false;
      let barHasFailed = false;

      const walk = (node: unknown): void => {
        if (Array.isArray(node)) {
          for (const item of node) walk(item);
          return;
        }
        if (!node || typeof node !== 'object') return;
        const record = node as Record<string, unknown>;
        if (record.type === 'RegularElement') {
          const attrs = Array.isArray(record.attributes) ? record.attributes : [];
          const cls = readStaticAttr(attrs, 'class') ?? '';
          if (cls) allClasses.push(cls);

          if (
            hasToken(cls, 'bg-muted') &&
            hasToken(cls, 'border-control-border') &&
            hasToken(cls, 'border') &&
            hasToken(cls, 'overflow-hidden')
          ) {
            foundBar = true;
            const barStrings: string[] = [];
            collectStaticStrings(record.fragment, barStrings);
            const joined = barStrings.join(' ');
            barHasMatched = hasToken(joined, 'bg-status-matched');
            barHasFailed = hasToken(joined, 'bg-status-failed');
          }
        }
        for (const [key, value] of Object.entries(record)) {
          if (key === 'metadata' || key === 'parent') continue;
          walk(value);
        }
      };

      walk(ast.fragment);
      expect(foundBar, `${rel} should render bordered bg-muted stacked bar`).toBe(true);
      expect(barHasMatched, `${rel} stacked bar should use bg-status-matched`).toBe(true);
      expect(barHasFailed, `${rel} stacked bar should use bg-status-failed`).toBe(true);
      expect(
        allClasses.some((c) => hasToken(c, 'bg-status-failed') && hasToken(c, 'size-1.5'))
      ).toBe(true);
      for (const cls of allClasses) {
        expect(cls).not.toMatch(/bg-primary\//);
        expect(cls).not.toMatch(/(?:^|\s)bg-destructive(?=$|\s|\/)/);
      }
    }

    // 2. SourceFileRow.svelte: STATE_META dots
    {
      const rel = 'components/directories/SourceFileRow.svelte';
      const src = readFileSync(resolve(here, rel), 'utf8');
      const ast = parseSvelte(src, { modern: true });
      const moduleStrings: string[] = [];
      collectStaticStrings(ast.module, moduleStrings);
      expect(moduleStrings).toContain('bg-status-matched');
      expect(moduleStrings).toContain('bg-status-failed');
      for (const str of moduleStrings) {
        expect(str).not.toMatch(/bg-primary\//);
        expect(str).not.toMatch(/^bg-destructive(?:\/|$)/);
      }
    }

    // 3. directories/+page.svelte: heroSegs + bordered hero bar track with gap-px
    {
      const rel = '../routes/(app)/directories/+page.svelte';
      const src = readFileSync(resolve(here, rel), 'utf8');
      const ast = parseSvelte(src, { modern: true });
      const instanceStrings: string[] = [];
      collectStaticStrings(ast.instance, instanceStrings);
      expect(instanceStrings).toContain('bg-status-matched');
      expect(instanceStrings).toContain('bg-status-failed');
      for (const str of instanceStrings) {
        expect(str).not.toMatch(/bg-primary\//);
        expect(str).not.toMatch(/^bg-destructive(?:\/|$)/);
      }

      let foundHeroTrack = false;
      const walk = (node: unknown): void => {
        if (Array.isArray(node)) {
          for (const item of node) walk(item);
          return;
        }
        if (!node || typeof node !== 'object') return;
        const record = node as Record<string, unknown>;
        if (record.type === 'RegularElement' && record.name === 'div') {
          const attrs = Array.isArray(record.attributes) ? record.attributes : [];
          const cls = readStaticAttr(attrs, 'class') ?? '';
          if (
            hasToken(cls, 'bg-muted') &&
            hasToken(cls, 'gap-px') &&
            hasToken(cls, 'rounded-full')
          ) {
            foundHeroTrack = true;
            expect(hasToken(cls, 'border-control-border')).toBe(true);
            expect(hasToken(cls, 'border')).toBe(true);
          }
        }
        for (const [key, value] of Object.entries(record)) {
          if (key === 'metadata' || key === 'parent') continue;
          walk(value);
        }
      };

      walk(ast.fragment);
      expect(foundHeroTrack, `${rel} should render bordered bg-muted hero track with gap-px`).toBe(
        true
      );
    }
  });
});

describe('semantic --segmented-thumb-border token contrast (WCAG 2.2 SC 1.4.11)', () => {
  it('exposes --color-segmented-thumb-border in @theme inline', () => {
    expect(tokens.theme['--color-segmented-thumb-border']).toBe('var(--segmented-thumb-border)');
  });

  it('clears 3.0:1 against composited track and thumb in light and light prefers-contrast: more', () => {
    const lightBorder = tokens.light['--segmented-thumb-border'];
    expect(lightBorder).toBe('#76767a');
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
    expect(lightHcBorder).toBe('#57575c');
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
    expect(darkBorder).toBe('#c7c7cc');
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
    expect(darkHcBorder).toBe('#e5e5ea');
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
    expect(npBorder).toBe('#ffffff');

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
    expect(npHcBorder).toBe('#ffffff');
    // 0.80 high-contrast dim scrim over pure white produces rgb(51,51,51) (#333333).
    const npHcTrack = compositeRgbaOverHex(tokens.nowPlayingHighContrast['--muted'], '#333333');
    const npHcThumb = compositeRgbaOverHex(
      tokens.nowPlayingHighContrast['--segmented-thumb'],
      npHcTrack
    );
    expect(contrastRatio(npHcBorder, npHcTrack)).toBeGreaterThanOrEqual(3.0);
    expect(contrastRatio(npHcBorder, npHcThumb)).toBeGreaterThanOrEqual(3.0);
  });

  it('renders border-segmented-thumb-border, forced-colors borders, active/inactive text contrast, and focus rings across all four segmented primitives', () => {
    // 1. SegmentedControl
    const segmentedHtml = render(SegmentedControl, {
      props: {
        items: [
          { value: 'a', label: 'First' },
          { value: 'b', label: 'Second' }
        ],
        value: 'a',
        label: 'View switcher',
        role: 'radiogroup'
      }
    }).body;
    const thumbMatch = /<span[^>]*data-slot="segmented-control-thumb"[^>]*class="([^"]+)"/.exec(
      segmentedHtml
    );
    expect(thumbMatch, 'SegmentedControl thumb should render').not.toBeNull();
    const thumbCls = thumbMatch?.[1] ?? '';
    expect(hasToken(thumbCls, 'border')).toBe(true);
    expect(hasToken(thumbCls, 'border-segmented-thumb-border')).toBe(true);
    expect(hasToken(thumbCls, 'forced-colors:border-2')).toBe(true);
    expect(hasToken(thumbCls, 'forced-colors:border-[CanvasText]')).toBe(true);

    const buttonMatches = [
      ...segmentedHtml.matchAll(/<button[^>]*data-state="(active|inactive)"[^>]*class="([^"]+)"/g)
    ];
    expect(buttonMatches).toHaveLength(2);
    const activeBtnCls = buttonMatches.find((m) => m[1] === 'active')?.[2] ?? '';
    const inactiveBtnCls = buttonMatches.find((m) => m[1] === 'inactive')?.[2] ?? '';
    expect(hasToken(activeBtnCls, 'text-foreground')).toBe(true);
    expect(hasToken(activeBtnCls, 'text-muted-foreground')).toBe(false);
    expect(hasToken(activeBtnCls, 'focus-visible:ring-2')).toBe(true);
    expect(hasToken(activeBtnCls, 'focus-visible:ring-ring')).toBe(true);
    expect(hasToken(inactiveBtnCls, 'text-muted-foreground')).toBe(true);
    expect(hasToken(inactiveBtnCls, 'focus-visible:ring-2')).toBe(true);

    // 2. SectionTabsV2
    const tabsHtml = render(SectionTabsV2, {
      props: {
        tabs: [
          { id: 'overview', label: 'Overview', href: '/overview' },
          { id: 'tracks', label: 'Tracks', href: '/tracks' }
        ],
        active: 'overview',
        label: 'Library views'
      }
    }).body;
    const linkMatches = [...tabsHtml.matchAll(/<a[^>]*class="([^"]+)"/g)];
    expect(linkMatches).toHaveLength(2);
    const activeTabCls = linkMatches[0]?.[1] ?? '';
    const inactiveTabCls = linkMatches[1]?.[1] ?? '';
    expect(hasToken(activeTabCls, 'border')).toBe(true);
    expect(hasToken(activeTabCls, 'border-segmented-thumb-border')).toBe(true);
    expect(hasToken(activeTabCls, 'text-foreground')).toBe(true);
    expect(hasToken(activeTabCls, 'forced-colors:border-2')).toBe(true);
    expect(hasToken(activeTabCls, 'forced-colors:border-[CanvasText]')).toBe(true);
    expect(hasToken(activeTabCls, 'focus-visible:ring-2')).toBe(true);
    expect(hasToken(activeTabCls, 'focus-visible:ring-ring')).toBe(true);
    expect(hasToken(inactiveTabCls, 'border')).toBe(true);
    expect(hasToken(inactiveTabCls, 'border-transparent')).toBe(true);
    expect(hasToken(inactiveTabCls, 'text-muted-foreground')).toBe(true);

    // 3. Toggle variant="segmented"
    const segmentedToggleHtml = render(Toggle, {
      props: { variant: 'segmented', pressed: true }
    }).body;
    const toggleCls = /class="([^"]+)"/.exec(segmentedToggleHtml)?.[1] ?? '';
    expect(hasToken(toggleCls, 'border')).toBe(true);
    expect(hasToken(toggleCls, 'border-transparent')).toBe(true);
    expect(hasToken(toggleCls, 'data-[state=on]:border-segmented-thumb-border')).toBe(true);
    expect(hasToken(toggleCls, 'aria-pressed:border-segmented-thumb-border')).toBe(true);
    expect(hasToken(toggleCls, 'data-[state=on]:forced-colors:border-2')).toBe(true);
    expect(hasToken(toggleCls, 'data-[state=on]:forced-colors:border-[CanvasText]')).toBe(true);
    expect(hasToken(toggleCls, 'aria-pressed:forced-colors:border-2')).toBe(true);
    expect(hasToken(toggleCls, 'aria-pressed:forced-colors:border-[CanvasText]')).toBe(true);
    expect(hasToken(toggleCls, 'dark:data-[state=on]:bg-white/[0.14]')).toBe(true);
    expect(hasToken(toggleCls, 'dark:aria-pressed:bg-white/[0.14]')).toBe(true);
    expect(hasToken(toggleCls, 'text-muted-foreground')).toBe(true);
    expect(hasToken(toggleCls, 'data-[state=on]:text-foreground')).toBe(true);
    expect(hasToken(toggleCls, 'aria-pressed:text-foreground')).toBe(true);
    expect(hasToken(toggleCls, 'focus-ring')).toBe(true);

    // 4. AccountPanel Appearance picker (AST assertion)
    const accountPanelSrc = readFileSync(
      resolve(here, 'components/v2/AccountPanel.svelte'),
      'utf8'
    );
    const accountPanelAst = parseSvelte(accountPanelSrc, { modern: true });
    let appearanceRadioItemCls: string | null = null;

    const findAppearanceRadio = (node: unknown, inAppearanceGroup: boolean): void => {
      if (Array.isArray(node)) {
        for (const item of node) findAppearanceRadio(item, inAppearanceGroup);
        return;
      }
      if (!node || typeof node !== 'object') return;
      const record = node as Record<string, unknown>;
      const attrs = Array.isArray(record.attributes) ? record.attributes : [];
      const isAppearanceGroup =
        record.type === 'Component' &&
        record.name === 'DropdownMenuPrimitive.RadioGroup' &&
        readStaticAttr(attrs, 'aria-label')?.trim() === 'Appearance';

      if (
        inAppearanceGroup &&
        record.type === 'Component' &&
        record.name === 'DropdownMenuPrimitive.RadioItem'
      ) {
        appearanceRadioItemCls = readStaticAttr(attrs, 'class');
        return;
      }
      for (const [key, value] of Object.entries(record)) {
        if (key === 'metadata' || key === 'parent') continue;
        findAppearanceRadio(value, inAppearanceGroup || isAppearanceGroup);
      }
    };

    findAppearanceRadio(accountPanelAst.fragment, false);
    expect(appearanceRadioItemCls, 'AccountPanel Appearance RadioItem should exist').not.toBeNull();
    const radioCls = appearanceRadioItemCls ?? '';
    expect(hasToken(radioCls, 'border')).toBe(true);
    expect(hasToken(radioCls, 'border-transparent')).toBe(true);
    expect(hasToken(radioCls, 'text-muted-foreground')).toBe(true);
    expect(hasToken(radioCls, 'data-[state=checked]:bg-segmented-thumb')).toBe(true);
    expect(hasToken(radioCls, 'data-[state=checked]:border-segmented-thumb-border')).toBe(true);
    expect(hasToken(radioCls, 'data-[state=checked]:text-foreground')).toBe(true);
    expect(hasToken(radioCls, 'data-[state=checked]:forced-colors:border-2')).toBe(true);
    expect(hasToken(radioCls, 'data-[state=checked]:forced-colors:border-[CanvasText]')).toBe(true);
    expect(hasToken(radioCls, 'data-highlighted:ring-2')).toBe(true);
    expect(hasToken(radioCls, 'data-highlighted:ring-ring')).toBe(true);
  });
});

describe('interactive primary and destructive tint contrast (WCAG 2.2 SC 1.4.3)', () => {
  it('raises dark --primary and --destructive-text while preserving light tokens and Increase Contrast separation', () => {
    expect(tokens.dark['--popover']).toBe('#2c2c2e');
    expect(tokens.dark['--primary']).toBe('#36cc5c');
    expect(tokens.dark['--destructive']).toBe('#cc272e');
    expect(tokens.dark['--destructive-text']).toBe('#ff7a73');

    // Light-mode :root tokens remain unchanged.
    expect(tokens.light['--primary']).toBe('#006b1f');
    expect(tokens.light['--destructive-text']).toBe('#b71824');

    // Default dark tokens stay visually distinct below the prefers-contrast: more dark tier.
    expect(tokens.darkHighContrast['--primary']).toBe('#4ce070');
    expect(tokens.darkHighContrast['--destructive-text']).toBe('#ff8a82');
    expect(relativeLuminance(tokens.dark['--primary'])).toBeLessThan(
      relativeLuminance(tokens.darkHighContrast['--primary'])
    );
    expect(relativeLuminance(tokens.dark['--destructive-text'])).toBeLessThan(
      relativeLuminance(tokens.darkHighContrast['--destructive-text'])
    );

    // Filled primary button label contrast (#000000 on #36cc5c reaches 9.95:1).
    const filledRatio = contrastRatio(
      tokens.dark['--primary-foreground'],
      tokens.dark['--primary']
    );
    expect(filledRatio).toBeGreaterThanOrEqual(4.5);
    expect(Number(filledRatio.toFixed(2))).toBeGreaterThanOrEqual(9.95);
  });

  it('clears WCAG 4.5:1 on dark --popover (#2c2c2e) across Button, DropdownMenuItem, and linked Badge interactive tint states', () => {
    const popover = tokens.dark['--popover'];
    const primary = tokens.dark['--primary'];
    const destructive = tokens.dark['--destructive'];
    const destructiveText = tokens.dark['--destructive-text'];

    // Button tinted & linked Badge tinted: rest (bg-primary/12), hover & aria-expanded (bg-primary/18)
    const tintedRest = contrastRatioRgb(
      hexToRgb(primary),
      compositeHexOverHexRgb(primary, 0.12, popover)
    );
    const tintedHoverOrExpanded = contrastRatioRgb(
      hexToRgb(primary),
      compositeHexOverHexRgb(primary, 0.18, popover)
    );
    expect(tintedRest).toBeGreaterThanOrEqual(4.5);
    expect(Number(tintedRest.toFixed(2))).toBeGreaterThanOrEqual(5.3);
    expect(tintedHoverOrExpanded).toBeGreaterThanOrEqual(4.5);
    expect(Number(tintedHoverOrExpanded.toFixed(2))).toBeGreaterThanOrEqual(4.7);

    // Button destructive: rest (dark:bg-destructive/12), aria-expanded (bg-destructive/15), hover (dark:hover:bg-destructive/18)
    const destructiveRest = contrastRatioRgb(
      hexToRgb(destructiveText),
      compositeHexOverHexRgb(destructive, 0.12, popover)
    );
    const destructiveExpanded = contrastRatioRgb(
      hexToRgb(destructiveText),
      compositeHexOverHexRgb(destructive, 0.15, popover)
    );
    const destructiveHover = contrastRatioRgb(
      hexToRgb(destructiveText),
      compositeHexOverHexRgb(destructive, 0.18, popover)
    );
    expect(destructiveRest).toBeGreaterThanOrEqual(4.5);
    expect(Number(destructiveRest.toFixed(2))).toBeGreaterThanOrEqual(5.17);
    expect(destructiveExpanded).toBeGreaterThanOrEqual(4.5);
    expect(Number(destructiveExpanded.toFixed(2))).toBeGreaterThanOrEqual(5.07);
    expect(destructiveHover).toBeGreaterThanOrEqual(4.5);
    expect(Number(destructiveHover.toFixed(2))).toBeGreaterThanOrEqual(4.97);

    // DropdownMenuItem destructive focus: dark:data-[variant=destructive]:focus:bg-destructive/20
    const dropdownDestructiveFocus = contrastRatioRgb(
      hexToRgb(destructiveText),
      compositeHexOverHexRgb(destructive, 0.2, popover)
    );
    expect(dropdownDestructiveFocus).toBeGreaterThanOrEqual(4.5);
    expect(Number(dropdownDestructiveFocus.toFixed(2))).toBeGreaterThanOrEqual(4.89);
  });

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

  it('keeps Button, DropdownMenuItem, and linked Badge consuming shared semantic tint tokens without local hex overrides', () => {
    const hexColorRe = /#[0-9a-fA-F]{3,8}/;

    const tintedBtn = render(Button, { props: { variant: 'tinted' } }).body;
    expect(tintedBtn).toContain('bg-primary/12');
    expect(tintedBtn).toContain('text-primary');
    expect(tintedBtn).toContain('hover:bg-primary/18');
    expect(tintedBtn).toContain('aria-expanded:bg-primary/18');
    expect(tintedBtn).not.toMatch(hexColorRe);

    const destructiveBtn = render(Button, { props: { variant: 'destructive' } }).body;
    expect(destructiveBtn).toContain('bg-destructive/10');
    expect(destructiveBtn).toContain('hover:bg-destructive/15');
    expect(destructiveBtn).toContain('dark:bg-destructive/12');
    expect(destructiveBtn).toContain('dark:hover:bg-destructive/18');
    expect(destructiveBtn).toContain('aria-expanded:bg-destructive/15');
    expect(destructiveBtn).toContain('text-destructive-text');
    expect(destructiveBtn).not.toMatch(hexColorRe);

    const linkedTintedBadge = render(Badge, {
      props: { variant: 'tinted', href: '/library' }
    }).body;
    expect(linkedTintedBadge).toContain('bg-primary/12');
    expect(linkedTintedBadge).toContain('text-primary');
    expect(linkedTintedBadge).toContain('[a]:hover:bg-primary/18');
    expect(linkedTintedBadge).not.toMatch(hexColorRe);

    const menuItemSrc = readFileSync(
      resolve(here, 'components/ui/dropdown-menu/dropdown-menu-item.svelte'),
      'utf8'
    );
    expect(menuItemSrc).toContain('data-[variant=destructive]:text-destructive-text');
    expect(menuItemSrc).toContain('data-[variant=destructive]:focus:bg-destructive/10');
    expect(menuItemSrc).toContain('dark:data-[variant=destructive]:focus:bg-destructive/20');
    expect(menuItemSrc).not.toMatch(hexColorRe);
  });
});
