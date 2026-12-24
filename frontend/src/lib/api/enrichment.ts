import { API_PREFIX } from '#lib/library-requests.ts';

export type EnrichmentTriggerResult =
  | { ok: true; jobId: string }
  | { ok: false; status: number; message: string };

async function triggerEnrichmentJob(path: string): Promise<EnrichmentTriggerResult> {
  const response = await fetch(`${API_PREFIX}${path}`, {
    method: 'POST',
    cache: 'no-store'
  });
  const body = (await response.json().catch(() => ({}))) as Record<string, string>;
  if (response.ok) {
    return { ok: true, jobId: body.jobId ?? '' };
  }
  return {
    ok: false,
    status: response.status,
    message: body.message ?? `Request failed: ${response.status}`
  };
}

export async function triggerEnrichmentScan(): Promise<EnrichmentTriggerResult> {
  return triggerEnrichmentJob('/api/enrichment/scan');
}
