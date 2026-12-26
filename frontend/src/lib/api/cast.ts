import { requestJson } from '#lib/api/core.ts';

export interface CastStreamTokenResponse {
  streamUrl: string;
  coverUrl: string | null;
  contentType: string;
  transcoded: boolean;
  expiresAtUtc: string;
}

/**
 * Fetches short-lived (15 min) signed stream and cover URLs for casting a single song to a
 * Google Cast receiver without exposing browser session cookies.
 */
export function fetchCastStreamToken(songId: number): Promise<CastStreamTokenResponse> {
  return requestJson<CastStreamTokenResponse>(`/songs/${songId}/cast-token`);
}
