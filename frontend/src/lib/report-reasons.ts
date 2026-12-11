import type { SongReportReason } from '#lib/api-client.ts';

/** The reasons, in the order the sheet offers them, with the words a person picks from. */
export const REPORT_REASONS: readonly {
  id: SongReportReason;
  label: string;
  sublabel: string;
}[] = [
  { id: 'WrongSong', label: 'Wrong song', sublabel: 'Another track or artist, or not music' },
  {
    id: 'WrongVersion',
    label: 'Wrong version',
    sublabel: 'Live, remix, cover, sped up, instrumental…'
  },
  { id: 'BadAudio', label: 'Bad audio', sublabel: 'Cut off, low quality, noise or silence' },
  { id: 'Other', label: 'Something else', sublabel: 'Say what in the note' }
];

export function reportReasonLabel(reason: SongReportReason): string {
  return REPORT_REASONS.find((r) => r.id === reason)?.label ?? reason;
}
