/**
 * Shared library-view predicates.
 *
 * Historical note: this module used to derive whole client-side "sections" (recent / duplicates /
 * missing / queue) from the fetchSongsIfChanged() result, including a naive artist+title+duration duplicate
 * heuristic that diverged from the backend's detection. Those consumers are gone — duplicates are
 * now served by GET /api/library/duplicates (fingerprint-similarity clusters) and rendered in the
 * Inbox — so only the build-state predicate remains.
 */
import type { ApiSong } from '#lib/api-client.ts';

/**
 * A song is "built"/clean when it reached the destination library:
 * LibraryBuildStatus == Done (serialized as 3 or "Done") AND a destinationPath is set.
 * This implies it was enriched + matched first, so the main Library view can rely on it.
 *
 * Every row now carries `isBuilt`, computed server-side, and that is what this trusts. Shared rows
 * always had to: the payload deliberately omits `destinationPath` — the grantor's disk layout is
 * none of your business — so the client has nothing to infer build state from. Trusting the server
 * there is what removed the global "shared library mode" flag this module used to read: one rule,
 * both row kinds, no session-wide state. Own rows joined them so the definition lives on the side
 * that owns the enum rather than being re-spelled in each client.
 *
 * The derivation below stays as the fallback for a server older than the field. It can go once no
 * supported server predates it.
 */
export function isBuiltSong(s: ApiSong): boolean {
  if (typeof s.isBuilt === 'boolean') return s.isBuilt;
  if (!s.destinationPath) return false;
  const status = s.libraryBuildStatus;
  if (typeof status === 'number') return status === 3;
  if (typeof status === 'string') return status.toLowerCase() === 'done';
  return false;
}
