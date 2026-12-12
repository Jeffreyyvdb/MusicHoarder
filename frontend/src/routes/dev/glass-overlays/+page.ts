import { error } from '@sveltejs/kit';

/** The glass overlays probe's page (perf/src/web/glass-overlays-probe.ts): `vite dev` only. */
export function load(): void {
  if (!import.meta.env.DEV) error(404, 'Not found');
}
