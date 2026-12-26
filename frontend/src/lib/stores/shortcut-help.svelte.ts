/**
 * Shortcut-help store — owns the open/closed flag for the global Keyboard
 * shortcuts dialog. Mounted once via `LazyOverlay` at the `(app)` layout level
 * so the `?` / `Cmd/Ctrl+/` shortcut, Settings -> Preferences, and the Command
 * Palette can all drive the same dialog without pulling it into the initial
 * layout bundle.
 */

let isOpen = $state(false);

function setOpen(value: boolean): void {
  isOpen = value;
}

function toggle(): void {
  isOpen = !isOpen;
}

export const shortcutHelp = {
  get open() {
    return isOpen;
  },
  setOpen,
  toggle
};
