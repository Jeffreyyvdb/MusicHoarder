import { describe, expect, it } from 'vitest';
import type { ApiOverviewActivity } from '#lib/api-client.ts';
import { activitySubline } from '#lib/pipeline/recent-activity.ts';

type Kind = ApiOverviewActivity['kind'];

const song = (kind: Kind, artist: string | null = 'Artist'): ApiOverviewActivity => ({
  id: `${kind}-1`,
  kind,
  at: '2026-11-18T12:00:00Z',
  time: 'just now',
  subject: { type: 'song', songId: 1, title: 'Title', artist }
});

const album = (kind: Kind, artist: string | null = 'Artist'): ApiOverviewActivity => ({
  id: `${kind}-album-1`,
  kind,
  at: '2026-11-18T12:00:00Z',
  time: '3 min ago',
  subject: { type: 'album', album: 'Album', artist, count: 12 }
});

describe('recent activity labels', () => {
  it('leaves out a blank or missing artist', () => {
    expect(activitySubline(song('added', null))).toBe('Title');
    expect(activitySubline(song('added', '  '))).toBe('Title');
    expect(activitySubline(album('added', null))).toBe('Album');
  });
});
