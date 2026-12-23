import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import {
  getCachedDropdownMenuModule,
  loadDropdownMenuModule,
  resetDropdownMenuModuleCache
} from './lazy-dropdown-menu.ts';
import LazyDropdownMenu from './LazyDropdownMenu.svelte';

vi.mock('$app/state', () => ({ updated: { check: async () => false } }));

describe('LazyDropdownMenu', () => {
  beforeEach(() => {
    resetDropdownMenuModuleCache();
  });

  it('does not statically import dropdown-menu/index.ts in LazyDropdownMenu.svelte or lazy-dropdown-menu.ts', () => {
    const staticImportRe =
      /(?:^|[\n;])\s*(?:import|export)\s+(?!type\b)(?:[^'"]*?\s+from\s+)?['"]([^'"]+)['"]/g;

    for (const file of ['LazyDropdownMenu.svelte', 'lazy-dropdown-menu.ts']) {
      const source = readFileSync(join(import.meta.dirname, file), 'utf8');
      const staticSpecifiers = [...source.matchAll(staticImportRe)].map((m) => m[1]);
      expect(staticSpecifiers).not.toContain('./index.ts');
      expect(staticSpecifiers).not.toContain('#lib/components/ui/dropdown-menu/index.ts');
      expect(staticSpecifiers).not.toContain('bits-ui');
    }
  });

  it('renders the resting trigger placeholder with menu ARIA attributes and omits content during SSR', () => {
    const capturedProps: Array<Record<string, unknown>> = [];
    const trigger = createRawSnippet((getArgs: () => { props: Record<string, unknown> }) => {
      const { props } = getArgs();
      capturedProps.push(props);
      return {
        render: () =>
          `<button type="button" aria-haspopup="${String(props['aria-haspopup'])}" aria-expanded="${String(props['aria-expanded'])}">Sort</button>`
      };
    });
    const content = createRawSnippet(() => ({
      render: () => '<div data-slot="dropdown-menu-content">Menu Items</div>'
    }));

    const { body } = render(LazyDropdownMenu, {
      props: { trigger, content }
    });

    expect(body).toContain('aria-haspopup="menu"');
    expect(body).toContain('aria-expanded="false"');
    expect(body).toContain('Sort');
    expect(body).not.toContain('Menu Items');
    expect(capturedProps).toHaveLength(1);
    expect(typeof capturedProps[0]?.onclick).toBe('function');
    expect(typeof capturedProps[0]?.onkeydown).toBe('function');
  });

  it('renders nothing at rest when trigger is omitted (programmatic point-anchored mode)', () => {
    const content = createRawSnippet(() => ({
      render: () => '<div data-slot="dropdown-menu-content">Context Menu</div>'
    }));

    const { body } = render(LazyDropdownMenu, {
      props: { content }
    });

    expect(body).not.toContain('Context Menu');
    expect(body).not.toContain('<button');
  });

  it('opens on ArrowDown and ignores prevented events in the resting trigger handlers', () => {
    const onOpenChange = vi.fn();
    let triggerProps: Record<string, unknown> = {};
    const trigger = createRawSnippet((getArgs: () => { props: Record<string, unknown> }) => {
      triggerProps = getArgs().props;
      return { render: () => '<button type="button">Menu</button>' };
    });
    const content = createRawSnippet(() => ({ render: () => '<div>Items</div>' }));

    const { body } = render(LazyDropdownMenu, {
      props: { trigger, content, onOpenChange }
    });
    expect(body).toContain('Menu');

    const preventedClick = { defaultPrevented: true } as MouseEvent;
    (triggerProps.onclick as (e: MouseEvent) => void)(preventedClick);
    expect(onOpenChange).not.toHaveBeenCalled();

    const preventDefault = vi.fn();
    const arrowDown = {
      key: 'ArrowDown',
      defaultPrevented: false,
      preventDefault
    } as unknown as KeyboardEvent;
    (triggerProps.onkeydown as (e: KeyboardEvent) => void)(arrowDown);
    expect(preventDefault).toHaveBeenCalledTimes(1);
    expect(onOpenChange).toHaveBeenCalledWith(true);

    onOpenChange.mockClear();
    const normalClick = { defaultPrevented: false } as MouseEvent;
    (triggerProps.onclick as (e: MouseEvent) => void)(normalClick);
    expect(onOpenChange).toHaveBeenCalledWith(true);
  });

  it('caches the dynamically imported dropdown-menu module after first load', async () => {
    expect(getCachedDropdownMenuModule()).toBeNull();
    const first = await loadDropdownMenuModule();
    expect(first.Root).toBeDefined();
    expect(first.Content).toBeDefined();
    expect(getCachedDropdownMenuModule()).toBe(first);

    const second = await loadDropdownMenuModule();
    expect(second).toBe(first);
  }, 30_000);
});
