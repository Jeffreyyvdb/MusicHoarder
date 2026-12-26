import { render } from 'svelte/server';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { SleepTimerMode } from '#lib/stores/player.svelte.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

type CapturedItem = {
  kind: 'item' | 'checkbox';
  label: string;
  closeOnSelect?: boolean;
  checked?: boolean;
  onSelect?: () => void;
  onCheckedChange?: (checked: boolean) => void;
  el: HTMLElement & { focus: ReturnType<typeof vi.fn> };
};

type FakeElementOptions = {
  isConnected?: boolean;
  disabled?: boolean;
  attrs?: Record<string, string>;
};

function fakeElement(options: FakeElementOptions = {}) {
  const attrs = new Map<string, string>(Object.entries(options.attrs ?? {}));
  if (options.disabled) attrs.set('disabled', '');

  const el = {
    isConnected: options.isConnected ?? true,
    hidden: false,
    disabled: options.disabled ?? false,
    inert: false,
    focus: vi.fn(),
    getAttribute: (name: string) => attrs.get(name) ?? null,
    hasAttribute: (name: string) => attrs.has(name),
    closest: () => null
  };
  return el as unknown as HTMLElement & { focus: ReturnType<typeof vi.fn> };
}

const mockPlayer = {
  sleepTimerAvailable: true,
  sleepTimerMode: 'off' as SleepTimerMode,
  sleepTimerRemainingSeconds: 0,
  setSleepTimer: vi.fn((minutes: number) => {
    mockPlayer.sleepTimerMode = 'duration';
    mockPlayer.sleepTimerRemainingSeconds = minutes * 60;
  }),
  adjustSleepTimer: vi.fn((deltaMinutes: number) => {
    const next = mockPlayer.sleepTimerRemainingSeconds + deltaMinutes * 60;
    if (next <= 0) {
      mockPlayer.sleepTimerMode = 'off';
      mockPlayer.sleepTimerRemainingSeconds = 0;
    } else {
      mockPlayer.sleepTimerMode = 'duration';
      mockPlayer.sleepTimerRemainingSeconds = next;
    }
  }),
  setSleepTimerEndOfTrack: vi.fn(() => {
    mockPlayer.sleepTimerMode = 'end_of_track';
    mockPlayer.sleepTimerRemainingSeconds = 0;
  }),
  cancelSleepTimer: vi.fn(() => {
    mockPlayer.sleepTimerMode = 'off';
    mockPlayer.sleepTimerRemainingSeconds = 0;
  })
};

const captured: {
  items: CapturedItem[];
  subContentEl:
    | (HTMLElement & {
        contains: (node: Node | null) => boolean;
        querySelector: ReturnType<typeof vi.fn>;
      })
    | null;
  containedNodes: Set<unknown>;
  fallbackQueryTarget: HTMLElement | null;
} = {
  items: [],
  subContentEl: null,
  containedNodes: new Set(),
  fallbackQueryTarget: null
};

vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: mockPlayer
}));

vi.mock('#lib/components/ui/dropdown-menu/index.ts', () => {
  type RendererLike = { push: (content: string) => void };
  type RenderChildren = (renderer: RendererLike) => void;

  const PassThrough = (renderer: RendererLike, props?: { children?: RenderChildren }) => {
    props?.children?.(renderer);
  };

  function renderTrackedItem(
    renderer: RendererLike,
    index: number,
    children?: RenderChildren
  ): void {
    renderer.push(`<div data-test-item="${index}">`);
    children?.(renderer);
    renderer.push('</div>');
  }

  return {
    Sub: PassThrough,
    SubTrigger: PassThrough,
    SubContent: (
      renderer: RendererLike,
      props?: { ref?: HTMLElement | null; children?: RenderChildren }
    ) => {
      captured.items = [];
      const subEl =
        captured.subContentEl ??
        ({
          ...fakeElement({ attrs: { role: 'menu' } }),
          contains: (node: Node | null) => captured.containedNodes.has(node),
          querySelector: vi.fn(() => captured.fallbackQueryTarget)
        } as HTMLElement & {
          contains: (node: Node | null) => boolean;
          querySelector: ReturnType<typeof vi.fn>;
        });
      captured.subContentEl = subEl;
      if (props && 'ref' in props && props.ref !== subEl) {
        props.ref = subEl;
      }
      props?.children?.(renderer);
    },
    Label: PassThrough,
    Separator: () => {},
    Item: (
      renderer: RendererLike,
      props?: {
        ref?: HTMLElement | null;
        closeOnSelect?: boolean;
        onSelect?: () => void;
        children?: RenderChildren;
      }
    ) => {
      const el =
        (props?.ref as (HTMLElement & { focus: ReturnType<typeof vi.fn> }) | null | undefined) ??
        fakeElement({ attrs: { role: 'menuitem' } });
      captured.containedNodes.add(el);
      if (props && 'ref' in props && props.ref !== el) {
        props.ref = el;
      }
      const index = captured.items.length;
      captured.items.push({
        kind: 'item',
        label: '',
        closeOnSelect: props?.closeOnSelect,
        onSelect: props?.onSelect,
        el
      });
      renderTrackedItem(renderer, index, props?.children);
    },
    CheckboxItem: (
      renderer: RendererLike,
      props?: {
        ref?: HTMLElement | null;
        checked?: boolean;
        closeOnSelect?: boolean;
        onCheckedChange?: (checked: boolean) => void;
        children?: RenderChildren;
      }
    ) => {
      const el =
        (props?.ref as (HTMLElement & { focus: ReturnType<typeof vi.fn> }) | null | undefined) ??
        fakeElement({
          attrs: { role: 'menuitemcheckbox', 'aria-checked': String(Boolean(props?.checked)) }
        });
      captured.containedNodes.add(el);
      if (props && 'ref' in props && props.ref !== el) {
        props.ref = el;
      }
      const index = captured.items.length;
      captured.items.push({
        kind: 'checkbox',
        label: '',
        checked: props?.checked,
        closeOnSelect: props?.closeOnSelect,
        onCheckedChange: props?.onCheckedChange,
        el
      });
      renderTrackedItem(renderer, index, props?.children);
    }
  };
});

const { default: SleepTimerSubmenu } = await import('./SleepTimerSubmenu.svelte');

function extractPlainText(html: string): string {
  let out = '';
  let inTag = false;
  for (const ch of html) {
    if (ch === '<') {
      inTag = true;
    } else if (ch === '>') {
      inTag = false;
    } else if (!inTag) {
      out += ch;
    }
  }
  return out.replace(/\s+/g, ' ').trim();
}

function renderSubmenu() {
  captured.items = [];
  captured.subContentEl = null;
  captured.containedNodes = new Set();
  const result = render(SleepTimerSubmenu);
  for (const match of result.body.matchAll(/<div data-test-item="(\d+)">([\s\S]*?)<\/div>/g)) {
    const index = Number(match[1]);
    const text = extractPlainText(match[2]);
    if (captured.items[index]) {
      captured.items[index].label = text;
    }
  }
  return result;
}

function findItem(label: string): CapturedItem {
  const match = captured.items.find((item) => item.label === label);
  if (!match) {
    throw new Error(
      `Expected menu item "${label}", found: ${captured.items.map((i) => i.label).join(', ')}`
    );
  }
  return match;
}

describe('SleepTimerSubmenu accessibility state, announcements, and focus handoff', () => {
  beforeEach(() => {
    captured.items = [];
    captured.subContentEl = null;
    captured.containedNodes = new Set();
    captured.fallbackQueryTarget = null;
    mockPlayer.sleepTimerAvailable = true;
    mockPlayer.sleepTimerMode = 'off';
    mockPlayer.sleepTimerRemainingSeconds = 0;
    mockPlayer.setSleepTimer.mockClear();
    mockPlayer.adjustSleepTimer.mockClear();
    mockPlayer.setSleepTimerEndOfTrack.mockClear();
    mockPlayer.cancelSleepTimer.mockClear();
    liveAnnouncer.reset();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('renders End of track as a CheckboxItem with checked state and toggles between end_of_track and off with polite announcements', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');

    mockPlayer.sleepTimerMode = 'off';
    renderSubmenu();

    const unchecked = findItem('End of track');
    expect(unchecked.kind).toBe('checkbox');
    expect(unchecked.checked).toBe(false);

    unchecked.onCheckedChange?.(true);
    expect(mockPlayer.setSleepTimerEndOfTrack).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenLastCalledWith('Sleep timer: pausing at end of track.', {
      politeness: 'polite',
      channel: 'sleep-timer'
    });
    expect(liveAnnouncer.politeMessage).toBe('Sleep timer: pausing at end of track.');

    // Re-render in end_of_track mode and toggle off.
    renderSubmenu();

    const checked = findItem('End of track');
    expect(checked.kind).toBe('checkbox');
    expect(checked.checked).toBe(true);

    checked.onCheckedChange?.(false);
    expect(mockPlayer.cancelSleepTimer).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenLastCalledWith('Sleep timer cancelled.', {
      politeness: 'polite',
      channel: 'sleep-timer'
    });
    expect(liveAnnouncer.politeMessage).toBe('Sleep timer cancelled.');
  });

  it('announces polite updates on Add 5 minutes, Subtract 5 minutes, Cancel timer, and preset selections', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');

    mockPlayer.sleepTimerMode = 'duration';
    mockPlayer.sleepTimerRemainingSeconds = 600; // 10:00
    renderSubmenu();

    const addItem = findItem('Add 5 minutes');
    const subtractItem = findItem('Subtract 5 minutes');
    const cancelItem = findItem('Cancel timer');
    const preset30 = findItem('30 minutes');

    expect(addItem.closeOnSelect).toBe(false);
    expect(subtractItem.closeOnSelect).toBe(false);

    addItem.onSelect?.();
    expect(mockPlayer.adjustSleepTimer).toHaveBeenCalledWith(5);
    expect(announceSpy).toHaveBeenLastCalledWith('Sleep timer: pausing in 15:00.', {
      politeness: 'polite',
      channel: 'sleep-timer'
    });

    subtractItem.onSelect?.();
    expect(mockPlayer.adjustSleepTimer).toHaveBeenCalledWith(-5);
    expect(announceSpy).toHaveBeenLastCalledWith('Sleep timer: pausing in 10:00.', {
      politeness: 'polite',
      channel: 'sleep-timer'
    });

    preset30.onSelect?.();
    expect(mockPlayer.setSleepTimer).toHaveBeenCalledWith(30);
    expect(announceSpy).toHaveBeenLastCalledWith('Sleep timer: pausing in 30:00.', {
      politeness: 'polite',
      channel: 'sleep-timer'
    });

    cancelItem.onSelect?.();
    expect(mockPlayer.cancelSleepTimer).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenLastCalledWith('Sleep timer cancelled.', {
      politeness: 'polite',
      channel: 'sleep-timer'
    });
  });

  it('transfers focus to the 15 minutes preset after tick when Subtract 5 minutes cancels the timer', async () => {
    mockPlayer.sleepTimerMode = 'duration';
    mockPlayer.sleepTimerRemainingSeconds = 240; // 4:00 — subtracting 5m cancels the timer
    renderSubmenu();

    const subtractItem = findItem('Subtract 5 minutes');
    const firstPreset = findItem('15 minutes');
    const body = fakeElement();
    const doc = {
      activeElement: subtractItem.el,
      body,
      documentElement: fakeElement()
    };
    vi.stubGlobal('document', doc);

    subtractItem.onSelect?.();
    // Simulate the active section unmounting and focus falling to document.body.
    (subtractItem.el as unknown as { isConnected: boolean }).isConnected = false;
    doc.activeElement = body;

    expect(mockPlayer.sleepTimerMode).toBe('off');
    expect(liveAnnouncer.politeMessage).toBe('Sleep timer cancelled.');

    await Promise.resolve();
    expect(firstPreset.el.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
  });

  it('falls back to the first enabled menuitem inside SubContent when the first preset ref is unavailable', async () => {
    mockPlayer.sleepTimerMode = 'duration';
    mockPlayer.sleepTimerRemainingSeconds = 180;
    renderSubmenu();

    const subtractItem = findItem('Subtract 5 minutes');
    const firstPreset = findItem('15 minutes');
    const fallbackItem = fakeElement({ attrs: { role: 'menuitem' } });
    (firstPreset.el as unknown as { isConnected: boolean }).isConnected = false;
    captured.fallbackQueryTarget = fallbackItem;

    const body = fakeElement();
    const doc = {
      activeElement: subtractItem.el,
      body,
      documentElement: fakeElement()
    };
    vi.stubGlobal('document', doc);

    subtractItem.onSelect?.();
    doc.activeElement = body;

    await Promise.resolve();
    expect(captured.subContentEl?.querySelector).toHaveBeenCalled();
    expect(fallbackItem.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
  });

  it('keeps focus on Subtract 5 minutes when subtraction leaves time remaining', async () => {
    mockPlayer.sleepTimerMode = 'duration';
    mockPlayer.sleepTimerRemainingSeconds = 900; // 15:00 -> 10:00
    renderSubmenu();

    const subtractItem = findItem('Subtract 5 minutes');
    const firstPreset = findItem('15 minutes');
    const doc = {
      activeElement: subtractItem.el,
      body: fakeElement(),
      documentElement: fakeElement()
    };
    vi.stubGlobal('document', doc);

    subtractItem.onSelect?.();
    await Promise.resolve();

    expect(mockPlayer.sleepTimerMode).toBe('duration');
    expect(firstPreset.el.focus).not.toHaveBeenCalled();
  });
});
