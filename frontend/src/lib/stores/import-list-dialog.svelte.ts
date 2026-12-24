/**
 * Open state of the single list import sheet mounted in the `(app)` layout, so Playlists and the
 * places music is added from share it.
 */
let isOpen = $state(false);

export const importListDialog = {
  get isOpen(): boolean {
    return isOpen;
  },
  set isOpen(value: boolean) {
    isOpen = value;
  },
  open(): void {
    isOpen = true;
  }
};
