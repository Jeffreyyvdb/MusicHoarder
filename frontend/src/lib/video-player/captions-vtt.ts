import { parseLrc } from '#lib/lyrics/parse-lrc.ts';

/** Fallback duration for the final cue when track duration is unavailable or precedes the last line. */
const DEFAULT_TAIL_MS = 5000;

export interface BuildCaptionsVttOptions {
  /** Video-minus-audio sync offset in milliseconds (matches `video-follow.ts`). */
  offsetMs?: number;
  /** Track duration in seconds, used to close the final cue on the video clock. */
  durationS?: number;
  /** Optional secondary synced LRC (translation/pronunciation) merged on a second cue line. */
  secondarySynced?: string;
}

/** Formats a non-negative millisecond timestamp as `HH:MM:SS.mmm` for WebVTT. */
export function formatVttTimestamp(ms: number): string {
  const clamped = Math.max(0, Math.round(ms));
  const hours = Math.floor(clamped / 3_600_000);
  const minutes = Math.floor((clamped % 3_600_000) / 60_000);
  const seconds = Math.floor((clamped % 60_000) / 1000);
  const millis = clamped % 1000;
  return `${String(hours).padStart(2, '0')}:${String(minutes).padStart(2, '0')}:${String(seconds).padStart(2, '0')}.${String(millis).padStart(3, '0')}`;
}

/** Escapes characters that have special syntax meaning inside a WebVTT cue payload. */
function escapeVttText(text: string): string {
  return text
    .replaceAll('\r', '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replace(/\n{2,}/g, '\n');
}

/**
 * Converts synced LRC lyrics into a WebVTT document shifted onto the video element's clock
 * (`videoTime = audioTime + offsetMs / 1000`). Returns `null` when no timed cues remain.
 */
export function buildCaptionsVtt(
  syncedLyrics: string,
  options: BuildCaptionsVttOptions = {}
): string | null {
  const lines = parseLrc(syncedLyrics);
  if (lines.length === 0) return null;

  const offsetMs = Number.isFinite(options.offsetMs) ? (options.offsetMs ?? 0) : 0;
  const durationS = options.durationS ?? 0;
  const hasDuration = Number.isFinite(durationS) && durationS > 0;

  const secondary = options.secondarySynced ? parseLrc(options.secondarySynced) : [];
  const secondaryByTime = new Map<number, string>();
  for (const line of secondary) {
    if (line.text && !secondaryByTime.has(line.timeMs)) {
      secondaryByTime.set(line.timeMs, line.text);
    }
  }

  const cues: string[] = [];

  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (!line.text) continue;

    const rawStartMs = line.timeMs + offsetMs;

    // Close the cue at the next distinct timestamp so empty break lines clear captions
    // and tied timestamps share the same end boundary.
    let nextTimeMs: number | null = null;
    for (let j = i + 1; j < lines.length; j++) {
      if (lines[j].timeMs > line.timeMs) {
        nextTimeMs = lines[j].timeMs;
        break;
      }
    }

    const rawEndMs =
      nextTimeMs !== null
        ? nextTimeMs + offsetMs
        : hasDuration
          ? durationS * 1000 + offsetMs
          : rawStartMs + DEFAULT_TAIL_MS;

    if (rawEndMs <= 0) continue;

    const startMs = Math.max(0, rawStartMs);
    const endMs = rawEndMs > startMs ? rawEndMs : startMs + DEFAULT_TAIL_MS;

    const secondaryText =
      secondary.length === lines.length
        ? (secondary[i]?.text ?? '')
        : (secondaryByTime.get(line.timeMs) ?? '');

    const payload = secondaryText
      ? `${escapeVttText(line.text)}\n${escapeVttText(secondaryText)}`
      : escapeVttText(line.text);

    cues.push(`${formatVttTimestamp(startMs)} --> ${formatVttTimestamp(endMs)}\n${payload}`);
  }

  if (cues.length === 0) return null;
  return `WEBVTT\n\n${cues.join('\n\n')}\n`;
}
