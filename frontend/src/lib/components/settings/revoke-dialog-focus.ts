/**
 * Where focus goes when a revoke dialog closes: back to the button that opened it, unless the revoke
 * was confirmed, which removes that button and moves focus itself.
 */
export function createRevokeDialogFocus<Id>(triggerOf: (id: Id) => HTMLElement | null | undefined) {
  let restoreId: Id | null = null;
  let suppressed = false;
  return {
    opened(id: Id): void {
      restoreId = id;
      suppressed = false;
    },
    confirmed(): void {
      suppressed = true;
      restoreId = null;
    },
    onCloseAutoFocus(e: Event): void {
      const id = restoreId;
      restoreId = null;
      if (suppressed) {
        e.preventDefault();
        suppressed = false;
        return;
      }
      if (id === null) return;
      const trigger = triggerOf(id);
      if (trigger?.isConnected) {
        e.preventDefault();
        trigger.focus({ preventScroll: true });
      }
    }
  };
}
