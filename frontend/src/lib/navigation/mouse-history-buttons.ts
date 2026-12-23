const BACK = 3;
const FORWARD = 4;

/**
 * Make the mouse's Back and Forward buttons walk the history in Safari. Chromium and Firefox do
 * this themselves; WebKit only reports the buttons to the page, so there, and only there, the page
 * has to act on them (doing it everywhere would go back twice).
 */
export function installMouseHistoryButtons(): (() => void) | undefined {
  if (!navigator.vendor.startsWith('Apple')) return;

  const onMouseUp = (event: MouseEvent) => {
    if (event.button !== BACK && event.button !== FORWARD) return;
    event.preventDefault();
    if (event.button === BACK) history.back();
    else history.forward();
  };
  // WebKit follows a link on any button but the right one, so Back over a link would open it.
  const onAuxClick = (event: MouseEvent) => {
    if (event.button === BACK || event.button === FORWARD) event.preventDefault();
  };

  // Capture, so a control that stops propagation cannot swallow the button.
  window.addEventListener('mouseup', onMouseUp, { capture: true });
  window.addEventListener('auxclick', onAuxClick, { capture: true });
  return () => {
    window.removeEventListener('mouseup', onMouseUp, { capture: true });
    window.removeEventListener('auxclick', onAuxClick, { capture: true });
  };
}
