import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { resetDropdownMenuModuleCache } from './lazy-dropdown-menu.ts';
import LazyDropdownMenu from './LazyDropdownMenu.svelte';

vi.mock('$app/state', () => ({ updated: { check: async () => false } }));

describe('LazyDropdownMenu', () => {
  beforeEach(() => {
    resetDropdownMenuModuleCache();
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
});
