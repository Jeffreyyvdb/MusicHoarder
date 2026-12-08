import { IsMobile } from '#lib/hooks/is-mobile.svelte.js';
import { getContext, setContext } from 'svelte';
import { SIDEBAR_KEYBOARD_SHORTCUT } from './constants.js';

type Getter<T> = () => T;

export type SidebarStateProps = {
  /**
   * A getter function that returns the current open state of the sidebar.
   * We use a getter function here to support `bind:open` on the `Sidebar.Provider`
   * component.
   */
  open: Getter<boolean>;

  /**
   * A function that sets the open state of the sidebar. To support `bind:open`, we need
   * a source of truth for changing the open state to ensure it will be synced throughout
   * the sub-components and any `bind:` references.
   */
  setOpen: (open: boolean) => void;

  /**
   * Unique ID linking `Sidebar.Trigger` (`aria-controls`) to the `sidebar-container` element.
   */
  contentId?: string;
};

export class SidebarState {
  readonly props: SidebarStateProps;
  readonly contentId: string;
  open = $derived.by(() => this.props.open());
  openMobile = $state(false);
  setOpen: SidebarStateProps['setOpen'];
  triggerEl: HTMLElement | null = null;
  #isMobile: IsMobile;
  state = $derived.by(() => (this.open ? 'expanded' : 'collapsed'));

  constructor(props: SidebarStateProps) {
    this.setOpen = props.setOpen;
    this.contentId = props.contentId ?? 'sidebar-content';
    this.#isMobile = new IsMobile();
    this.props = props;
  }

  // Convenience getter for checking if the sidebar is mobile
  // without this, we would need to use `sidebar.isMobile.current` everywhere
  get isMobile() {
    return this.#isMobile.current;
  }

  // Event handler to apply to the `<svelte:window>`
  handleShortcutKeydown = (e: KeyboardEvent) => {
    if (e.key === SIDEBAR_KEYBOARD_SHORTCUT && (e.metaKey || e.ctrlKey)) {
      // Leave the key to the browser where there is no sidebar to toggle (see toggle()).
      if (this.#isMobile.current) return;
      e.preventDefault();
      this.toggle();
    }
  };

  setOpenMobile = (value: boolean) => {
    this.openMobile = value;
  };

  // Desktop only. Below md the app has no sidebar at all — the tab bar and each page's nav bar
  // replaced the off-canvas drawer — so Cmd/Ctrl+B from a hardware keyboard on an iPhone (or an
  // iPad in a narrow Split View) must not resurrect it.
  toggle = () => {
    if (this.#isMobile.current) return;
    this.setOpen(!this.open);
  };

  /**
   * Restores keyboard focus to the mounted `Sidebar.Trigger` when the currently focused element
   * lives inside `container`. Called from `$effect.pre` before `inert` is applied so the browser
   * does not drop focus onto `document.body`.
   */
  restoreFocusIfContained = (container: Pick<Node, 'contains'> | null) => {
    if (typeof document === 'undefined' || !container) return;
    const active = document.activeElement;
    if (active && container.contains(active)) {
      this.triggerEl?.focus();
    }
  };
}

const SYMBOL_KEY = 'scn-sidebar';

/**
 * Instantiates a new `SidebarState` instance and sets it in the context.
 *
 * @param props The constructor props for the `SidebarState` class.
 * @returns  The `SidebarState` instance.
 */
export function setSidebar(props: SidebarStateProps): SidebarState {
  return setContext(Symbol.for(SYMBOL_KEY), new SidebarState(props));
}

/**
 * Retrieves the `SidebarState` instance from the context. This is a class instance,
 * so you cannot destructure it.
 * @returns The `SidebarState` instance.
 */
export function useSidebar(): SidebarState {
  return getContext(Symbol.for(SYMBOL_KEY));
}
