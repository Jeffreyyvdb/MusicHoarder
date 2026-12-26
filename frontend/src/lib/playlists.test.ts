import { describe, expect, it } from 'vitest';
import type { PlaylistSource } from '#lib/api-client.ts';
import {
  canCollaborate,
  canEditTracks,
  isCollaborative,
  isPlaylistOwner,
  missingLabel,
  playlistKindLabel,
  trackCountLabel
} from './playlists';

const source = (type: PlaylistSource['type']): PlaylistSource => ({
  id: 1,
  type,
  name: 'Road trip',
  autoSync: true
});

describe('playlist wording', () => {
  it('counts tracks', () => {
    expect(trackCountLabel(1)).toBe('1 track');
    expect(trackCountLabel(42)).toBe('42 tracks');
  });

  it('only mentions missing tracks for a synced playlist that has some', () => {
    expect(missingLabel({ source: source('spotifyPlaylist'), missingCount: 8 })).toBe(
      '8 not in your library yet'
    );
    expect(missingLabel({ source: source('spotifyPlaylist'), missingCount: 0 })).toBeNull();
    expect(missingLabel({ source: null, missingCount: 3 })).toBeNull();
  });

  it('computes collaborator permissions and collaborative kind labels', () => {
    expect(isPlaylistOwner({})).toBe(true);
    expect(isPlaylistOwner({ role: 'owner' })).toBe(true);
    expect(isPlaylistOwner({ role: 'editor' })).toBe(false);
    expect(isPlaylistOwner({ role: 'viewer' })).toBe(false);

    expect(canEditTracks({ role: 'owner' })).toBe(true);
    expect(canEditTracks({ role: 'editor' })).toBe(true);
    expect(canEditTracks({ role: 'viewer' })).toBe(false);
    expect(canEditTracks({ isSmart: true, role: 'owner' })).toBe(false);

    expect(canCollaborate({ source: null, isSmart: false })).toBe(true);
    expect(canCollaborate({ source: source('imported'), isSmart: false })).toBe(true);
    expect(canCollaborate({ source: source('spotifyPlaylist'), isSmart: false })).toBe(false);
    expect(canCollaborate({ source: null, isSmart: true })).toBe(false);

    expect(isCollaborative({ role: 'owner', collaborators: [] })).toBe(false);
    expect(isCollaborative({ role: 'editor', collaborators: [] })).toBe(true);
    expect(
      isCollaborative({
        role: 'owner',
        collaborators: [{ userId: 'u2', displayName: 'Maya', role: 'editor', addedAtUtc: '' }]
      })
    ).toBe(true);

    expect(
      playlistKindLabel({
        source: null,
        isSmart: false,
        role: 'editor',
        ownerDisplayName: 'Alex'
      })
    ).toBe('Collaborative Playlist · Owned by Alex');
    expect(
      playlistKindLabel({
        source: null,
        isSmart: false,
        role: 'owner',
        collaborators: [{ userId: 'u2', displayName: 'Maya', role: 'viewer', addedAtUtc: '' }],
        ownerDisplayName: 'Alex'
      })
    ).toBe('Collaborative Playlist · Owned by Alex');
    expect(playlistKindLabel({ source: null, isSmart: false, role: 'owner' })).toBe('Playlist');
  });
});
