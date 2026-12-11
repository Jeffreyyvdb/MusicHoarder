import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { FOCUSABLE_SELECTOR, getFocusableElements, modalContain } from './modal-contain';

/**
 * Lightweight fake DOM for Node vitest: models parent/child traversal, attribute reads/writes,
 * focus tracking, visibility, and capture-phase document events.
 */
class FakeElement {
  tagName: string;
  parentElement: FakeElement | null = null;
  children: FakeElement[] = [];
  attrs = new Map<string, string>();
  display = 'block';
  visibility = 'visible';
  hasRects = true;
  acceptsFocus = true;

  constructor(tagName: string, attrs: Record<string, string> = {}) {
    this.tagName = tagName.toUpperCase();
    for (const [k, v] of Object.entries(attrs)) {
      this.attrs.set(k, v);
    }
  }

  append(...nodes: FakeElement[]): this {
    for (const node of nodes) {
      node.parentElement = this;
      this.children.push(node);
    }
    return this;
  }

  hasAttribute(name: string): boolean {
    return this.attrs.has(name);
  }

  getAttribute(name: string): string | null {
    return this.attrs.get(name) ?? null;
  }

  setAttribute(name: string, value: string): void {
    this.attrs.set(name, value);
  }

  removeAttribute(name: string): void {
    this.attrs.delete(name);
  }

  contains(other: FakeElement | null): boolean {
    for (let cur = other; cur; cur = cur.parentElement) {
      if (cur === this) return true;
    }
    return false;
  }

  matches(selector: string): boolean {
    if (selector === '[data-sonner-toaster]') {
      return this.attrs.has('data-sonner-toaster');
    }
    if (selector === '[aria-hidden="true"], [inert]') {
      return this.attrs.get('aria-hidden') === 'true' || this.attrs.has('inert');
    }
    if (selector === FOCUSABLE_SELECTOR) {
      if (this.attrs.has('disabled')) return false;
      if (this.attrs.get('tabindex') === '-1') return false;
      return (
        this.tagName === 'BUTTON' ||
        this.tagName === 'INPUT' ||
        this.tagName === 'SELECT' ||
        this.tagName === 'TEXTAREA' ||
        this.attrs.has('href') ||
        this.attrs.has('tabindex')
      );
    }
    return false;
  }

  closest(selector: string): FakeElement | null {
    if (this.matches(selector)) return this;
    return this.parentElement?.closest(selector) ?? null;
  }

  querySelector(selector: string): FakeElement | null {
    return this.querySelectorAll(selector)[0] ?? null;
  }

  querySelectorAll(selector: string): FakeElement[] {
    const out: FakeElement[] = [];
    const walk = (el: FakeElement) => {
      for (const child of el.children) {
        if (child.matches(selector)) out.push(child);
        walk(child);
      }
    };
    walk(this);
    return out;
  }

  getClientRects(): DOMRect[] {
    return this.hasRects ? ([{ width: 10, height: 10 }] as DOMRect[]) : [];
  }

  focus(): void {
    if (this.acceptsFocus && this.closest('[inert]') === null) {
      fakeDoc.activeElement = this;
    }
  }
}

class FakeDocument extends EventTarget {
  body = new FakeElement('body');
  activeElement: FakeElement | null = null;
}

let fakeDoc: FakeDocument;

function dispatchKey(key: string, shiftKey = false): Event {
  const event = new Event('keydown', { cancelable: true });
  Object.assign(event, { key, shiftKey });
  fakeDoc.dispatchEvent(event);
  return event;
}

function dispatchFocusIn(target: FakeElement): Event {
  const event = new Event('focusin', { cancelable: true });
  Object.defineProperty(event, 'target', { value: target });
  fakeDoc.dispatchEvent(event);
  return event;
}

beforeEach(() => {
  fakeDoc = new FakeDocument();
  fakeDoc.activeElement = fakeDoc.body;
  vi.stubGlobal('document', fakeDoc);
  vi.stubGlobal('Element', FakeElement);
  vi.stubGlobal('HTMLElement', FakeElement);
  vi.stubGlobal('getComputedStyle', (el: FakeElement) => ({
    display: el.display,
    visibility: el.visibility
  }));
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('modalContain', () => {
  it('moves focus inside the container before hiding siblings and traps Tab / Shift+Tab', () => {
    const opener = new FakeElement('button');
    const dialog = new FakeElement('div', { tabindex: '-1' });
    const first = new FakeElement('button');
    const hiddenBtn = new FakeElement('button');
    hiddenBtn.display = 'none';
    const disabledBtn = new FakeElement('button', { disabled: '' });
    const slider = new FakeElement('div', { role: 'slider', tabindex: '0' });
    const last = new FakeElement('button');

    dialog.append(first, hiddenBtn, disabledBtn, slider, last);
    fakeDoc.body.append(opener, dialog);
    fakeDoc.activeElement = opener;

    const action = modalContain(dialog as unknown as HTMLElement, true);

    expect(fakeDoc.activeElement).toBe(first);
    expect(getFocusableElements(dialog as unknown as HTMLElement)).toEqual([first, slider, last]);

    // Tab on last wraps to first
    fakeDoc.activeElement = last;
    const forward = dispatchKey('Tab', false);
    expect(forward.defaultPrevented).toBe(true);
    expect(fakeDoc.activeElement).toBe(first);

    // Shift+Tab on first wraps to last
    const backward = dispatchKey('Tab', true);
    expect(backward.defaultPrevented).toBe(true);
    expect(fakeDoc.activeElement).toBe(last);

    // Tab on middle element lets browser advance naturally
    fakeDoc.activeElement = slider;
    const middle = dispatchKey('Tab', false);
    expect(middle.defaultPrevented).toBe(false);

    action?.destroy?.();
  });

  it('falls back to focusing the container itself when no focusable children exist', () => {
    const outside = new FakeElement('button');
    const dialog = new FakeElement('div');
    fakeDoc.body.append(outside, dialog);
    fakeDoc.activeElement = outside;

    const action = modalContain(dialog as unknown as HTMLElement, true);
    expect(dialog.getAttribute('tabindex')).toBe('-1');
    expect(fakeDoc.activeElement).toBe(dialog);

    const tab = dispatchKey('Tab', false);
    expect(tab.defaultPrevented).toBe(true);
    expect(fakeDoc.activeElement).toBe(dialog);

    action?.destroy?.();
    expect(dialog.hasAttribute('tabindex')).toBe(false);
  });

  it('marks non-ancestor siblings inert + aria-hidden up to body while preserving pre-existing holds and toasts', () => {
    // Simulates SongDetailHost: sidebar-wrapper already has inert + aria-hidden="true"
    const sidebarWrapper = new FakeElement('div', {
      'data-slot': 'sidebar-wrapper',
      inert: '',
      'aria-hidden': 'true'
    });
    const toasterSection = new FakeElement('section');
    const toasterList = new FakeElement('ol', { 'data-sonner-toaster': '' });
    toasterSection.append(toasterList);

    const songDetailPortal = new FakeElement('div', { role: 'dialog' });
    const headerBar = new FakeElement('header');
    const stage = new FakeElement('div');
    const caption = new FakeElement('div');
    const videoFrame = new FakeElement('div', { tabindex: '-1' });
    const playBtn = new FakeElement('button');
    videoFrame.append(playBtn);
    stage.append(videoFrame, caption);
    songDetailPortal.append(headerBar, stage);

    const scriptTag = new FakeElement('script');
    fakeDoc.body.append(sidebarWrapper, toasterSection, songDetailPortal, scriptTag);

    const action = modalContain(videoFrame as unknown as HTMLElement, true);

    // Siblings inside SongDetailHost are marked inert and aria-hidden
    expect(caption.hasAttribute('inert')).toBe(true);
    expect(caption.getAttribute('aria-hidden')).toBe('true');
    expect(headerBar.hasAttribute('inert')).toBe(true);
    expect(headerBar.getAttribute('aria-hidden')).toBe('true');

    // Toast container and <script> are untouched
    expect(toasterSection.hasAttribute('inert')).toBe(false);
    expect(toasterSection.getAttribute('aria-hidden')).toBeNull();
    expect(scriptTag.hasAttribute('inert')).toBe(false);

    // Ancestor chain and videoFrame itself are untouched
    expect(videoFrame.hasAttribute('inert')).toBe(false);
    expect(stage.hasAttribute('inert')).toBe(false);
    expect(songDetailPortal.hasAttribute('inert')).toBe(false);

    // Deactivate: only attributes added by modalContain are removed
    action?.update?.(false);

    expect(caption.hasAttribute('inert')).toBe(false);
    expect(caption.getAttribute('aria-hidden')).toBeNull();
    expect(headerBar.hasAttribute('inert')).toBe(false);
    expect(headerBar.getAttribute('aria-hidden')).toBeNull();

    // Pre-existing SongDetailHost holds on sidebar-wrapper remain intact!
    expect(sidebarWrapper.hasAttribute('inert')).toBe(true);
    expect(sidebarWrapper.getAttribute('aria-hidden')).toBe('true');

    action?.destroy?.();
  });

  it('contains standalone /share/[token] pages without sidebar-wrapper and restores prior aria-hidden values', () => {
    const shareHeader = new FakeElement('header', { 'aria-hidden': 'false' });
    const shareQueue = new FakeElement('section');
    const videoFrame = new FakeElement('div', { tabindex: '-1' });
    const playBtn = new FakeElement('button');
    videoFrame.append(playBtn);

    fakeDoc.body.append(shareHeader, videoFrame, shareQueue);

    const action = modalContain(videoFrame as unknown as HTMLElement, false);
    expect(shareHeader.hasAttribute('inert')).toBe(false);
    expect(shareQueue.hasAttribute('inert')).toBe(false);

    action?.update?.(true);
    expect(shareHeader.hasAttribute('inert')).toBe(true);
    expect(shareHeader.getAttribute('aria-hidden')).toBe('true');
    expect(shareQueue.hasAttribute('inert')).toBe(true);
    expect(shareQueue.getAttribute('aria-hidden')).toBe('true');

    action?.destroy?.();
    expect(shareHeader.hasAttribute('inert')).toBe(false);
    expect(shareHeader.getAttribute('aria-hidden')).toBe('false');
    expect(shareQueue.hasAttribute('inert')).toBe(false);
    expect(shareQueue.getAttribute('aria-hidden')).toBeNull();
  });

  it('redirects stray focusin back inside the container unless targeting a toast', () => {
    const outsideBtn = new FakeElement('button');
    const toaster = new FakeElement('div', { 'data-sonner-toaster': '' });
    const toastAction = new FakeElement('button');
    toaster.append(toastAction);

    const dialog = new FakeElement('div', { tabindex: '-1' });
    const innerBtn = new FakeElement('button');
    dialog.append(innerBtn);

    fakeDoc.body.append(outsideBtn, toaster, dialog);

    const action = modalContain(dialog as unknown as HTMLElement, true);
    expect(fakeDoc.activeElement).toBe(innerBtn);

    // Focus escaping to outside element is pulled back inside
    fakeDoc.activeElement = outsideBtn;
    dispatchFocusIn(outsideBtn);
    expect(fakeDoc.activeElement).toBe(innerBtn);

    // Focus moving into a toast stays on the toast
    fakeDoc.activeElement = toastAction;
    dispatchFocusIn(toastAction);
    expect(fakeDoc.activeElement).toBe(toastAction);

    action?.destroy?.();
  });
});
