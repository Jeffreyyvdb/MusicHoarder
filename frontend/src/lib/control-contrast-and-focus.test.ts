import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parse, type AtRule, type Container, type Rule } from 'postcss';
import { parse as parseSvelte } from 'svelte/compiler';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import Button from './components/ui/button/button.svelte';
import Input from './components/ui/input/input.svelte';
import InputGroup from './components/ui/input-group/input-group.svelte';
import SearchField from './components/ui/search-field/search-field.svelte';
import Switch from './components/ui/switch/switch.svelte';
import Textarea from './components/ui/textarea/textarea.svelte';
import Toggle from './components/ui/toggle/toggle.svelte';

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

function collectDecls(root: Container): {
  light: Record<string, string>;
  dark: Record<string, string>;
  lightHighContrast: Record<string, string>;
  darkHighContrast: Record<string, string>;
  theme: Record<string, string>;
} {
  const light: Record<string, string> = {};
  const dark: Record<string, string> = {};
  const lightHighContrast: Record<string, string> = {};
  const darkHighContrast: Record<string, string> = {};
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
  ])('clears 3.0:1 against all page and card surfaces in %s mode', (_label, themeTokens) => {
    const border = themeTokens['--control-border'];
    expect(border).toBeDefined();

    for (const surface of ['--background', '--background-grouped', '--card', '--card-elevated']) {
      const surfaceColor = themeTokens[surface];
      expect(surfaceColor).toBeDefined();
      expect(contrastRatio(border, surfaceColor)).toBeGreaterThanOrEqual(3.0);
    }
  });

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
    expect(input).toContain('aria-invalid:border-destructive');
    expect(input).not.toContain('border-transparent');

    const textarea = render(Textarea).body;
    expect(textarea).toContain('border-control-border');
    expect(textarea).toContain('focus-visible:border-ring');
    expect(textarea).toContain('aria-invalid:border-destructive');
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
    const borderedButton = render(Button, { props: { variant: 'bordered' } }).body;
    expect(borderedButton).toContain('border-control-border');
    expect(borderedButton).toContain('focus-ring');
    expect(borderedButton).not.toContain('border-border');
    expect(borderedButton).not.toContain('border-transparent');

    const borderedLink = render(Button, {
      props: { variant: 'bordered', href: '/pipeline' }
    }).body;
    expect(borderedLink).toContain('border-control-border');
    expect(borderedLink).toContain('focus-ring');
    expect(borderedLink).not.toContain('border-border');
    expect(borderedLink).not.toContain('border-transparent');

    const outlineToggle = render(Toggle, { props: { variant: 'outline' } }).body;
    expect(outlineToggle).toContain('border-control-border');
    expect(outlineToggle).toContain('focus-ring');
    expect(outlineToggle).not.toContain('border-border');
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
});
