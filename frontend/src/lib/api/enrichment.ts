import { startJob } from '#lib/api/core.ts';

export type EnrichmentTriggerResult =
  | { ok: true; jobId: string }
  | { ok: false; status: number; message: string };

export async function triggerEnrichmentScan(): Promise<EnrichmentTriggerResult> {
  const { response, body, refusal } = await startJob('/api/enrichment/scan');
  return response.ok ? { ok: true, jobId: String(body.jobId ?? '') } : refusal;
}
