import type { LongPressPoint } from '#lib/actions/long-press.ts';

/**
 * One menu for a whole grid or list, anchored at the finger (or pointer) of whichever item opened
 * it, the way an iOS context menu grows out of the thing held.
 */
export class PointMenu<T> {
  item = $state<T | null>(null);
  open = $state(false);
  #point = $state<LongPressPoint>({ x: 0, y: 0 });
  readonly anchor = $derived.by(() => {
    const { x, y } = this.#point;
    return { getBoundingClientRect: () => new DOMRect(x, y, 0, 0) };
  });

  // The link or button that opened the menu, so focus goes back to it on close. The menu's own
  // trigger is a hidden stand-in (it anchors nowhere), and returning focus there left a keyboard or
  // Switch Control user on <body>.
  #opener: HTMLElement | null = null;
  readonly #itemSelector: string;

  /** `itemSelector` matches the element around one item's link. */
  constructor(itemSelector: string) {
    this.#itemSelector = itemSelector;
  }

  #openAt(item: T, point: LongPressPoint, opener: HTMLElement | null): void {
    this.item = item;
    this.#point = point;
    this.#opener = opener;
    this.open = true;
  }

  /** Opens under a long press. The hold is on the item's inner box, so its link is looked up. */
  openFromLongPress(item: T, point: LongPressPoint): void {
    const el = document.elementFromPoint(point.x, point.y);
    const link =
      el?.closest<HTMLElement>('a[href]') ??
      el?.closest<HTMLElement>(this.#itemSelector)?.querySelector<HTMLElement>('a[href]') ??
      null;
    this.#openAt(item, point, link);
  }

  openFromContextMenu(e: MouseEvent, item: T): void {
    e.preventDefault();
    const wrapper = e.currentTarget as HTMLElement;
    const link = wrapper.querySelector<HTMLElement>('a[href]') ?? wrapper;
    // The keyboard's Menu key (or Shift+F10) sends a contextmenu with no pointer position: open it
    // under the item's art instead of at the corner of the window.
    if (e.clientX === 0 && e.clientY === 0) {
      const r = link.getBoundingClientRect();
      this.#openAt(item, { x: r.left + 8, y: r.top + Math.min(r.height, r.width) }, link);
      return;
    }
    this.#openAt(item, { x: e.clientX, y: e.clientY }, link);
  }

  openFromButton(e: MouseEvent, item: T): void {
    const button = e.currentTarget as HTMLElement;
    const rect = button.getBoundingClientRect();
    this.#openAt(item, { x: rect.left, y: rect.bottom }, button);
  }

  /** For the menu content's `onCloseAutoFocus`. */
  restoreFocus = (e: Event): void => {
    if (!this.#opener?.isConnected) return;
    e.preventDefault();
    this.#opener.focus({ preventScroll: true });
  };
}
