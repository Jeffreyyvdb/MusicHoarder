/**
 * Running build version store — loaded once per browser session after mount so `(app)` routes
 * (which disable SSR) never block initial render or library fetches on `/api/version`. All `(app)`
 * surfaces read this shared snapshot and fall back to `page.data.appVersion` when SSR supplied it.
 */
import { getVersion } from '#lib/api/version.ts';

let current = $state<string | null>(null);
let loaded = $state(false);
let inFlight = false;

async function load(): Promise<void> {
  if (inFlight) return;
  inFlight = true;
  try {
    current = await getVersion();
  } catch {
    // Optional chrome: keep null if `/api/version` fails or times out.
  } finally {
    loaded = true;
    inFlight = false;
  }
}

export const appVersionStore = {
  get current() {
    return current;
  },
  get loaded() {
    return loaded;
  },
  /** First load only. Reads reactive state, so call it under `untrack` from an effect. */
  ensureLoaded(): void {
    if (!loaded && !inFlight) void load();
  }
};
