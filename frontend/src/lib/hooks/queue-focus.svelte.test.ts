import { afterEach, describe, expect, it, vi } from 'vitest';
import { QueueFocus } from './queue-focus.svelte';

type FakeElement = {
  id: string;
  attrs: Record<string, string>;
  parent: FakeElement | null;
  children: FakeElement[];
  isConnected: boolean;
  disabled: boolean;
  hidden: boolean;
  focus: ReturnType<typeof vi.fn>;
  getAttribute: (name: string) => string | null;
  closest: (selector: string) => FakeElement | null;
  contains: (node: unknown) => boolean;
  querySelector: (selector: string) => FakeElement | null;
  querySelectorAll: (selector: string) => FakeElement[];
};

function matchesSelector(el: FakeElement, selector: string): boolean {
  const attrEq = /^\[([^=\]]+)="([^"]*)"\]$/.exec(selector);
  if (attrEq) {
    const [, name, expected] = attrEq;
    return el.attrs[name] === expected;
  }
  const attrPresent = /^\[([^=\]]+)\]$/.exec(selector);
  if (attrPresent) {
    return attrPresent[1] in el.attrs;
  }
  return false;
}

function createFakeDom() {
  let activeElement: FakeElement | null = null;
  const body = makeEl('body', {}, true);
  const documentElement = makeEl('html', {}, true);
  body.parent = documentElement;
  documentElement.children.push(body);
  activeElement = body;

  function makeEl(id: string, attrs: Record<string, string> = {}, connected = true): FakeElement {
    const el: FakeElement = {
      id,
      attrs: { ...attrs },
      parent: null,
      children: [],
      isConnected: connected,
      disabled: false,
      hidden: false,
      focus: vi.fn(() => {
        activeElement = el;
      }),
      getAttribute(name: string) {
        return name in el.attrs ? el.attrs[name] : null;
      },
      closest(selector: string) {
        let cur: FakeElement | null = el;
        while (cur) {
          if (matchesSelector(cur, selector)) return cur;
          cur = cur.parent;
        }
        return null;
      },
      contains(node: unknown) {
        let cur = node as FakeElement | null;
        while (cur) {
          if (cur === el) return true;
          cur = cur.parent;
        }
        return false;
      },
      querySelector(selector: string) {
        return el.querySelectorAll(selector)[0] ?? null;
      },
      querySelectorAll(selector: string) {
        const out: FakeElement[] = [];
        const walk = (node: FakeElement) => {
          for (const child of node.children) {
            if (matchesSelector(child, selector)) out.push(child);
            walk(child);
          }
        };
        walk(el);
        return out;
      }
    };
    return el;
  }

  function append(parent: FakeElement, child: FakeElement) {
    child.parent = parent;
    setConnected(child, parent.isConnected);
    parent.children.push(child);
    return child;
  }

  function remove(child: FakeElement) {
    if (child.parent) {
      child.parent.children = child.parent.children.filter((c) => c !== child);
      child.parent = null;
    }
    setConnected(child, false);
    if (activeElement && !activeElement.isConnected) {
      activeElement = body;
    }
  }

  function setConnected(node: FakeElement, connected: boolean) {
    node.isConnected = connected;
    for (const child of node.children) setConnected(child, connected);
  }

  vi.stubGlobal('document', {
    get activeElement() {
      return activeElement;
    },
    body,
    documentElement
  });

  vi.stubGlobal('requestAnimationFrame', (cb: FrameRequestCallback) => {
    cb(0);
    return 1;
  });

  return {
    body,
    makeEl,
    append,
    remove,
    setActive(el: FakeElement | null) {
      activeElement = el;
    },
    getActive() {
      return activeElement;
    }
  };
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('QueueFocus', () => {
  it('keeps focus on the active element when it remains connected and enabled', async () => {
    const dom = createFakeDom();
    const container = dom.append(dom.body, dom.makeEl('queue', { 'data-queue-root': '' }));
    const acceptBtn = dom.append(container, dom.makeEl('accept', { 'data-queue-focus': 'accept' }));

    const qf = new QueueFocus({ container: () => container as unknown as HTMLElement });
    dom.setActive(acceptBtn);

    expect(qf.capture({ itemKey: 1 })).toBe(true);
    const restored = await qf.restore();

    expect(restored).toBe(true);
    expect(dom.getActive()).toBe(acceptBtn);
  });

  it('moves focus to the matching control in the next item at the same index when an item unmounts', async () => {
    const dom = createFakeDom();
    const container = dom.append(dom.body, dom.makeEl('queue', { 'data-queue-root': '' }));

    const itemA = dom.append(container, dom.makeEl('item-a', { 'data-queue-item': 'a' }));
    const mergeA = dom.append(itemA, dom.makeEl('merge-a', { 'data-queue-focus': 'merge' }));
    dom.append(itemA, dom.makeEl('dismiss-a', { 'data-queue-focus': 'dismiss' }));

    const itemB = dom.append(container, dom.makeEl('item-b', { 'data-queue-item': 'b' }));
    const mergeB = dom.append(itemB, dom.makeEl('merge-b', { 'data-queue-focus': 'merge' }));
    dom.append(itemB, dom.makeEl('dismiss-b', { 'data-queue-focus': 'dismiss' }));

    const qf = new QueueFocus({ container: () => container as unknown as HTMLElement });
    dom.setActive(mergeA);

    expect(qf.capture({ itemKey: 'a' })).toBe(true);
    dom.remove(itemA);
    expect(dom.getActive()).toBe(dom.body);

    const restored = await qf.restore();
    expect(restored).toBe(true);
    expect(mergeB.focus).toHaveBeenCalledTimes(1);
    expect(dom.getActive()).toBe(mergeB);
  });

  it('moves focus to the previous item when the last item in the list unmounts', async () => {
    const dom = createFakeDom();
    const container = dom.append(dom.body, dom.makeEl('queue', { 'data-queue-root': '' }));

    const itemA = dom.append(container, dom.makeEl('item-a', { 'data-queue-item': 'a' }));
    const dismissA = dom.append(itemA, dom.makeEl('dismiss-a', { 'data-queue-focus': 'dismiss' }));

    const itemB = dom.append(container, dom.makeEl('item-b', { 'data-queue-item': 'b' }));
    const dismissB = dom.append(itemB, dom.makeEl('dismiss-b', { 'data-queue-focus': 'dismiss' }));

    const qf = new QueueFocus({ container: () => container as unknown as HTMLElement });
    dom.setActive(dismissB);

    expect(qf.capture({ itemKey: 'b' })).toBe(true);
    dom.remove(itemB);

    const restored = await qf.restore();
    expect(restored).toBe(true);
    expect(dismissA.focus).toHaveBeenCalledTimes(1);
    expect(dom.getActive()).toBe(dismissA);
  });

  it('focuses the swapped control when a local button is replaced (e.g. Re-enrich to Open in review)', async () => {
    const dom = createFakeDom();
    const container = dom.append(dom.body, dom.makeEl('queue', { 'data-queue-root': '' }));
    const reenrichBtn = dom.append(
      container,
      dom.makeEl('reenrich', { 'data-queue-focus': 'resolve' })
    );

    const qf = new QueueFocus({ container: () => container as unknown as HTMLElement });
    dom.setActive(reenrichBtn);

    expect(qf.capture({ itemKey: 42, control: 'resolve' })).toBe(true);
    dom.remove(reenrichBtn);
    const openInReviewLink = dom.append(
      container,
      dom.makeEl('open-review', { 'data-queue-focus': 'resolve' })
    );

    const restored = await qf.restore();
    expect(restored).toBe(true);
    expect(openInReviewLink.focus).toHaveBeenCalledTimes(1);
    expect(dom.getActive()).toBe(openInReviewLink);
  });

  it('focuses the detail heading when a local button unmounts without a matching replacement', async () => {
    const dom = createFakeDom();
    const container = dom.append(dom.body, dom.makeEl('queue', { 'data-queue-root': '' }));
    const heading = dom.append(
      container,
      dom.makeEl('detail-heading', { tabindex: '-1', 'data-queue-detail-heading': '' })
    );
    const keepThisBtn = dom.append(container, dom.makeEl('keep-this'));

    const qf = new QueueFocus({ container: () => container as unknown as HTMLElement });
    dom.setActive(keepThisBtn);

    expect(qf.capture({ itemKey: 7 })).toBe(true);
    dom.remove(keepThisBtn);

    const restored = await qf.restore();
    expect(restored).toBe(true);
    expect(heading.focus).toHaveBeenCalledTimes(1);
    expect(dom.getActive()).toBe(heading);
  });

  it('focuses the empty-state heading when the last item unmounts and the queue becomes empty', async () => {
    const dom = createFakeDom();
    const container = dom.append(dom.body, dom.makeEl('queue', { 'data-queue-root': '' }));
    const refreshBtn = dom.append(container, dom.makeEl('refresh', { 'data-queue-fallback': '' }));
    const itemA = dom.append(container, dom.makeEl('item-a', { 'data-queue-item': 'a' }));
    const rightBtn = dom.append(itemA, dom.makeEl('right-a', { 'data-queue-focus': 'right' }));

    const qf = new QueueFocus({ container: () => container as unknown as HTMLElement });
    dom.setActive(rightBtn);

    expect(qf.capture({ itemKey: 'a' })).toBe(true);
    dom.remove(itemA);
    const emptyHeading = dom.append(
      container,
      dom.makeEl('empty', { tabindex: '-1', 'data-queue-empty': '' })
    );

    const restored = await qf.restore();
    expect(restored).toBe(true);
    expect(emptyHeading.focus).toHaveBeenCalledTimes(1);
    expect(refreshBtn.focus).not.toHaveBeenCalled();
    expect(dom.getActive()).toBe(emptyHeading);
  });

  it('falls back to the toolbar refresh button when no empty-state heading is rendered', async () => {
    const dom = createFakeDom();
    const container = dom.append(dom.body, dom.makeEl('queue', { 'data-queue-root': '' }));
    const refreshBtn = dom.append(container, dom.makeEl('refresh', { 'data-queue-fallback': '' }));
    const itemA = dom.append(container, dom.makeEl('item-a', { 'data-queue-item': 'a' }));
    const actionBtn = dom.append(itemA, dom.makeEl('action-a', { 'data-queue-focus': 'act' }));

    const qf = new QueueFocus({ container: () => container as unknown as HTMLElement });
    dom.setActive(actionBtn);

    expect(qf.capture({ itemKey: 'a' })).toBe(true);
    dom.remove(itemA);

    const restored = await qf.restore();
    expect(restored).toBe(true);
    expect(refreshBtn.focus).toHaveBeenCalledTimes(1);
    expect(dom.getActive()).toBe(refreshBtn);
  });

  it('does not move focus when activeElement was outside the queue container', async () => {
    const dom = createFakeDom();
    const outsideBtn = dom.append(dom.body, dom.makeEl('sidebar-link'));
    const container = dom.append(dom.body, dom.makeEl('queue', { 'data-queue-root': '' }));
    const itemA = dom.append(container, dom.makeEl('item-a', { 'data-queue-item': 'a' }));
    const itemB = dom.append(container, dom.makeEl('item-b', { 'data-queue-item': 'b' }));
    const btnB = dom.append(itemB, dom.makeEl('btn-b', { 'data-queue-focus': 'merge' }));

    const qf = new QueueFocus({ container: () => container as unknown as HTMLElement });
    dom.setActive(outsideBtn);

    expect(qf.capture({ itemKey: 'a' })).toBe(false);
    dom.remove(itemA);

    const restored = await qf.restore();
    expect(restored).toBe(false);
    expect(btnB.focus).not.toHaveBeenCalled();
    expect(dom.getActive()).toBe(outsideBtn);
  });

  it('does not hijack focus if the user tabbed outside the queue while the request ran', async () => {
    const dom = createFakeDom();
    const outsideBtn = dom.append(dom.body, dom.makeEl('nav-link'));
    const container = dom.append(dom.body, dom.makeEl('queue', { 'data-queue-root': '' }));
    const itemA = dom.append(container, dom.makeEl('item-a', { 'data-queue-item': 'a' }));
    const btnA = dom.append(itemA, dom.makeEl('btn-a', { 'data-queue-focus': 'merge' }));
    const itemB = dom.append(container, dom.makeEl('item-b', { 'data-queue-item': 'b' }));
    const btnB = dom.append(itemB, dom.makeEl('btn-b', { 'data-queue-focus': 'merge' }));

    const qf = new QueueFocus({ container: () => container as unknown as HTMLElement });
    dom.setActive(btnA);

    expect(qf.capture({ itemKey: 'a' })).toBe(true);
    dom.setActive(outsideBtn);
    dom.remove(itemA);

    const restored = await qf.restore();
    expect(restored).toBe(false);
    expect(btnB.focus).not.toHaveBeenCalled();
    expect(dom.getActive()).toBe(outsideBtn);
  });

  it('isolates nested queue roots so outer queues do not query inner history items', async () => {
    const dom = createFakeDom();
    const outer = dom.append(dom.body, dom.makeEl('outer', { 'data-queue-root': '' }));
    const outerItem = dom.append(outer, dom.makeEl('cluster', { 'data-queue-item': 'c1' }));
    const outerBtn = dom.append(outerItem, dom.makeEl('merge', { 'data-queue-focus': 'merge' }));

    const inner = dom.append(outer, dom.makeEl('history', { 'data-queue-root': '' }));
    const innerItem = dom.append(inner, dom.makeEl('hist-1', { 'data-queue-item': 'h1' }));
    const innerBtn = dom.append(innerItem, dom.makeEl('revert', { 'data-queue-focus': 'revert' }));

    const qf = new QueueFocus({ container: () => outer as unknown as HTMLElement });
    dom.setActive(outerBtn);

    expect(qf.capture({ itemKey: 'c1' })).toBe(true);
    dom.remove(outerItem);
    const outerEmpty = dom.append(
      outer,
      dom.makeEl('outer-empty', { tabindex: '-1', 'data-queue-empty': '' })
    );

    const restored = await qf.restore();
    expect(restored).toBe(true);
    expect(innerBtn.focus).not.toHaveBeenCalled();
    expect(outerEmpty.focus).toHaveBeenCalledTimes(1);
    expect(dom.getActive()).toBe(outerEmpty);
  });

  it('supports forced capture for portalled confirmation dialogs', async () => {
    const dom = createFakeDom();
    const dialogBtn = dom.append(dom.body, dom.makeEl('dialog-confirm'));
    const container = dom.append(dom.body, dom.makeEl('queue', { 'data-queue-root': '' }));
    const emptyHeading = dom.append(
      container,
      dom.makeEl('empty', { tabindex: '-1', 'data-queue-empty': '' })
    );

    const qf = new QueueFocus({ container: () => container as unknown as HTMLElement });
    dom.setActive(dialogBtn);

    expect(qf.capture({ force: true, index: 0 })).toBe(true);
    dom.remove(dialogBtn);

    const restored = await qf.restore();
    expect(restored).toBe(true);
    expect(emptyHeading.focus).toHaveBeenCalledTimes(1);
    expect(dom.getActive()).toBe(emptyHeading);
  });
});
