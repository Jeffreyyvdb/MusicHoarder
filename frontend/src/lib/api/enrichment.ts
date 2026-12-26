import { startJob } from '#lib/api/core.ts';

export type EnrichmentTriggerResult =
  | { ok: true; jobId: string }
  | { ok: false; status: number; message: string };

async function triggerEnrichmentJob(path: string): Promise<EnrichmentTriggerResult> {
  const { response, body, refusal } = await startJob(path);
  return response.ok ? { ok: true, jobId: String(body.jobId ?? '') } : refusal;
}

export async function triggerEnrichmentScan(): Promise<EnrichmentTriggerResult> {
  return triggerEnrichmentJob('/api/enrichment/scan');
}
