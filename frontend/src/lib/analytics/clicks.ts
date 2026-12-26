import { pagePath } from './page-path.ts';
import type { EventData } from './umami.ts';

/**
 * Reports every button, link, switch and menu item by the fixed name the build wrote on it
 * (`data-ui`, see `scripts/usage/control-names.ts`). One listener for the whole app, so a new button
 * is counted without anyone remembering to. A click from the keyboard is a click here too.
 */

type ClickedControl = { name: string; data: EventData };

/** What was pressed, or null when it was no control or could not be used. */
export function readControl(target: Element, origin: string): ClickedControl | null {
  const control = target.closest('[data-ui]');
  const name = control?.getAttribute('data-ui');
  if (!control || !name) return null;
  if (control.matches(':disabled, [aria-disabled="true"], [data-disabled]')) return null;

  const data: EventData = {};
  const state = control.getAttribute('aria-checked') ?? control.getAttribute('aria-pressed');
  // Read before the click lands, so this is what it turns to. One of a set is only ever picked, and
  // a sort header (`data-picks`) stays pressed when it turns the order around.
  const oneOfASet = control.matches('[role="radio"], [role="menuitemradio"], [data-picks]');
  if (!oneOfASet && (state === 'true' || state === 'false'))
    data.turned = state === 'true' ? 'off' : 'on';

  const href = control.closest('a')?.getAttribute('href');
  if (href) {
    // Our own page by its name; another site by its host.
    const url = URL.canParse(href, origin) ? new URL(href, origin) : null;
    if (url?.origin === origin) data.to = pagePath(href);
    else if (url?.protocol.startsWith('http')) data.to = url.host;
  }
  return { name, data };
}

export function watchClicks(report: (name: string, data: EventData) => void): () => void {
  const onClick = (event: MouseEvent) => {
    if (!(event.target instanceof Element)) return;
    const clicked = readControl(event.target, window.location.origin);
    if (clicked) report(clicked.name, clicked.data);
  };
  // On the way down: a handler that stops the event does not hide it.
  document.addEventListener('click', onClick, { capture: true, passive: true });
  return () => document.removeEventListener('click', onClick, { capture: true });
}
