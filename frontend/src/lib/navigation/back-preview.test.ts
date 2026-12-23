import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { backPreviews, copyBackPreview } from './back-preview';

/** An element whose scroll offset is counted when read, since a read can force a layout. */
function fakeElement(scrollTop: number, children: unknown[] = []) {
  const listeners: ((event: { target: unknown }) => void)[] = [];
  const element = {
    reads: 0,
    get scrollTop() {
      element.reads++;
      return scrollTop;
    },
    scrollLeft: 0,
    style: {},
    clientWidth: 400,
    parentElement: {},
    removeAttribute: () => {},
    setAttribute: () => {},
    querySelectorAll: (selector: string) => (selector === '*' ? children : []),
    cloneNode: () =>
      fakeElement(
        0,
        children.map(() => fakeElement(0))
      ),
    addEventListener: (_: string, fn: (event: { target: unknown }) => void) => listeners.push(fn),
    removeEventListener: () => {},
    scroll: (target: unknown) => listeners.forEach((fn) => fn({ target }))
  };
  return element;
}

beforeEach(() => {
  vi.stubGlobal('document', { documentElement: { className: '', dataset: {} } });
  vi.stubGlobal('getComputedStyle', () => ({ backgroundColor: '' }));
});
afterEach(() => vi.unstubAllGlobals());

test('copies the offset of what scrolled and asks no other element for one', () => {
  const list = fakeElement(640);
  const rows = Array.from({ length: 50 }, () => fakeElement(0));
  const page = fakeElement(0, [list, ...rows]);
  backPreviews.watchScroll(page as unknown as HTMLElement);
  page.scroll(list);

  const { scroll } = copyBackPreview(page as unknown as HTMLElement);

  expect(scroll.map(({ top }) => top)).toEqual([640]);
  expect(rows.reduce((sum, row) => sum + row.reads, 0)).toBe(0);
});
