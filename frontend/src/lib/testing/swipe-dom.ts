import { vi } from 'vitest';

export class FakeElement extends EventTarget {
  style: Record<string, string> = {};
  dataset: Record<string, string> = {};
  children: FakeElement[] = [];
  innerHTML = '';
  setAttribute() {}
  append(child: FakeElement) {
    this.children.push(child);
  }
  prepend(child: FakeElement) {
    this.children.unshift(child);
  }
  querySelector() {
    return null;
  }
  getBoundingClientRect() {
    return { left: 0, top: 0, width: 400, height: 40 };
  }
}

export function stubSwipeDom() {
  vi.stubGlobal('HTMLElement', FakeElement);
  vi.stubGlobal('window', { matchMedia: () => ({ matches: false }) });
  vi.stubGlobal('getComputedStyle', () => ({ position: 'relative' }));
  vi.stubGlobal('navigator', { vibrate: vi.fn() });
  vi.stubGlobal('document', { createElement: () => new FakeElement() });
}
