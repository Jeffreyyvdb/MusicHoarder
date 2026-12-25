import { error } from '@sveltejs/kit';

/** The glass controls probe's page (perf/src/web/glass-controls-probe.ts): `vite dev` only. */
export function load(): void {
  if (!import.meta.env.DEV) error(404, 'Not found');
}
