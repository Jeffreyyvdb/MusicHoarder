import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import PlaylistNameSheet from './PlaylistNameSheet.svelte';
import {
  COVER_TOO_LARGE_ERROR,
  MAX_COVER_BYTES,
  canSavePlaylistDraft,
  commitPlaylistDraft,
  createPlaylistNameDraft,
  discardPlaylistDraft,
  resolveEffectiveCoverUrl,
  stageCoverFile,
  stageCoverRemoval,
  undoCoverEdit,
  type ObjectUrlApi
} from './playlist-name-sheet-state.ts';

function createMockUrlApi() {
  let counter = 0;
  const created: string[] = [];
  const revoked: string[] = [];
  const api: ObjectUrlApi = {
    createObjectURL: vi.fn(() => {
      counter += 1;
      const url = `blob:mock-cover-${counter}`;
      created.push(url);
      return url;
    }),
    revokeObjectURL: vi.fn((url: string) => {
      revoked.push(url);
    })
  };
  return { api, created, revoked };
}

function makeImageFile(name = 'cover.png', sizeBytes = 1024): File {
  const bytes = new Uint8Array(sizeBytes);
  return new File([bytes], name, { type: 'image/png' });
}

describe('playlist-name-sheet-state', () => {
  it('stages a valid cover file with an object URL preview and enables Save without network calls', () => {
    const { api, created, revoked } = createMockUrlApi();
    const initial = createPlaylistNameDraft({
      initialName: 'Late Night Vinyl',
      initialDescription: 'Ambient sessions',
      allowDescription: true
    });

    expect(canSavePlaylistDraft(initial)).toBe(false);
    expect(resolveEffectiveCoverUrl(initial, '/api/playlists/1/cover?v=1')).toBe(
      '/api/playlists/1/cover?v=1'
    );

    const file = makeImageFile('new-cover.png', 2048);
    const staged = stageCoverFile(initial, file, api);

    expect(staged.pendingCover).toEqual({
      kind: 'upload',
      file,
      previewUrl: 'blob:mock-cover-1'
    });
    expect(staged.coverError).toBeNull();
    expect(canSavePlaylistDraft(staged)).toBe(true);
    expect(resolveEffectiveCoverUrl(staged, '/api/playlists/1/cover?v=1')).toBe(
      'blob:mock-cover-1'
    );
    expect(created).toEqual(['blob:mock-cover-1']);
    expect(revoked).toEqual([]);
  });

  it('rejects cover files larger than 10 MB locally without clobbering existing staged edits', () => {
    const { api, created, revoked } = createMockUrlApi();
    const base = createPlaylistNameDraft({
      initialName: 'Late Night Vinyl',
      initialDescription: '',
      allowDescription: true
    });
    const firstFile = makeImageFile('valid.png', 512);
    const staged = stageCoverFile(base, firstFile, api);

    const oversized = {
      name: 'huge.png',
      size: MAX_COVER_BYTES + 1,
      type: 'image/png'
    } as File;
    const afterOversized = stageCoverFile(staged, oversized, api);

    expect(afterOversized.coverError).toBe(COVER_TOO_LARGE_ERROR);
    expect(afterOversized.pendingCover).toEqual(staged.pendingCover);
    expect(created).toEqual(['blob:mock-cover-1']);
    expect(revoked).toEqual([]);
  });

  it('revokes the previous object URL when replacing a staged cover file', () => {
    const { api, created, revoked } = createMockUrlApi();
    let draft = createPlaylistNameDraft({
      initialName: 'Late Night Vinyl',
      initialDescription: '',
      allowDescription: true
    });

    draft = stageCoverFile(draft, makeImageFile('first.png'), api);
    draft = stageCoverFile(draft, makeImageFile('second.png'), api);

    expect(created).toEqual(['blob:mock-cover-1', 'blob:mock-cover-2']);
    expect(revoked).toEqual(['blob:mock-cover-1']);
    expect(resolveEffectiveCoverUrl(draft, null)).toBe('blob:mock-cover-2');
  });

  it('stages cover removal with placeholder preview, enables Save, and supports Undo', () => {
    const { api } = createMockUrlApi();
    const serverCover = '/api/playlists/42/cover?v=3';
    const initial = createPlaylistNameDraft({
      initialName: 'Late Night Vinyl',
      initialDescription: 'Ambient sessions',
      allowDescription: true
    });

    const removed = stageCoverRemoval(initial, api);
    expect(removed.pendingCover).toEqual({ kind: 'remove' });
    expect(resolveEffectiveCoverUrl(removed, serverCover)).toBeNull();
    expect(canSavePlaylistDraft(removed)).toBe(true);

    const undone = undoCoverEdit(removed, api);
    expect(undone.pendingCover).toEqual({ kind: 'none' });
    expect(resolveEffectiveCoverUrl(undone, serverCover)).toBe(serverCover);
    expect(canSavePlaylistDraft(undone)).toBe(false);
  });

  it('allows choosing a new cover after staging removal and undoing back to original', () => {
    const { api, revoked } = createMockUrlApi();
    const serverCover = '/api/playlists/42/cover?v=3';
    let draft = createPlaylistNameDraft({
      initialName: 'Late Night Vinyl',
      initialDescription: '',
      allowDescription: true
    });

    draft = stageCoverRemoval(draft, api);
    draft = stageCoverFile(draft, makeImageFile('replacement.png'), api);
    expect(resolveEffectiveCoverUrl(draft, serverCover)).toBe('blob:mock-cover-1');

    draft = undoCoverEdit(draft, api);
    expect(revoked).toEqual(['blob:mock-cover-1']);
    expect(resolveEffectiveCoverUrl(draft, serverCover)).toBe(serverCover);
    expect(canSavePlaylistDraft(draft)).toBe(false);
  });

  it('discards all pending edits and revokes object URLs on Cancel without calling handlers', () => {
    const { api, revoked } = createMockUrlApi();
    let draft = createPlaylistNameDraft({
      initialName: 'Late Night Vinyl',
      initialDescription: 'Old desc',
      allowDescription: true
    });
    draft = { ...draft, name: 'Renamed', description: 'New desc' };
    draft = stageCoverFile(draft, makeImageFile('draft.png'), api);

    const discarded = discardPlaylistDraft(draft, api);
    expect(discarded.pendingCover).toEqual({ kind: 'none' });
    expect(discarded.error).toBeNull();
    expect(discarded.coverError).toBeNull();
    expect(revoked).toEqual(['blob:mock-cover-1']);
  });

  it('commits only cover upload when metadata did not change', async () => {
    const { api, revoked } = createMockUrlApi();
    const file = makeImageFile('only-cover.png');
    const draft = stageCoverFile(
      createPlaylistNameDraft({
        initialName: 'Late Night Vinyl',
        initialDescription: 'Same',
        allowDescription: true
      }),
      file,
      api
    );

    const onsubmit = vi.fn(async () => {});
    const onUploadCover = vi.fn(async () => {});
    const onRemoveCover = vi.fn(async () => {});

    const outcome = await commitPlaylistDraft(
      draft,
      { onsubmit, onUploadCover, onRemoveCover },
      api
    );

    expect(outcome.ok).toBe(true);
    if (outcome.ok) {
      expect(outcome.result).toEqual({ metadataChanged: false, coverAction: 'upload' });
      expect(outcome.draft.pendingCover).toEqual({ kind: 'none' });
    }
    expect(onsubmit).not.toHaveBeenCalled();
    expect(onUploadCover).toHaveBeenCalledExactlyOnceWith(file);
    expect(onRemoveCover).not.toHaveBeenCalled();
    expect(revoked).toEqual(['blob:mock-cover-1']);
  });

  it('commits only cover removal when metadata did not change', async () => {
    const { api } = createMockUrlApi();
    const draft = stageCoverRemoval(
      createPlaylistNameDraft({
        initialName: 'Late Night Vinyl',
        initialDescription: 'Same',
        allowDescription: true
      }),
      api
    );

    const onsubmit = vi.fn(async () => {});
    const onUploadCover = vi.fn(async () => {});
    const onRemoveCover = vi.fn(async () => {});

    const outcome = await commitPlaylistDraft(
      draft,
      { onsubmit, onUploadCover, onRemoveCover },
      api
    );

    expect(outcome.ok).toBe(true);
    if (outcome.ok) {
      expect(outcome.result).toEqual({ metadataChanged: false, coverAction: 'remove' });
      expect(outcome.draft.pendingCover).toEqual({ kind: 'none' });
    }
    expect(onsubmit).not.toHaveBeenCalled();
    expect(onUploadCover).not.toHaveBeenCalled();
    expect(onRemoveCover).toHaveBeenCalledOnce();
  });

  it('commits metadata and staged cover upload together in order', async () => {
    const { api, revoked } = createMockUrlApi();
    const callOrder: string[] = [];
    const file = makeImageFile('combo.png');
    let draft = createPlaylistNameDraft({
      initialName: 'Old Name',
      initialDescription: 'Old desc',
      allowDescription: true
    });
    draft = { ...draft, name: '  New Name  ', description: '  New desc  ' };
    draft = stageCoverFile(draft, file, api);

    const outcome = await commitPlaylistDraft(
      draft,
      {
        onsubmit: vi.fn(async (name, description) => {
          callOrder.push(`meta:${name}:${description}`);
        }),
        onUploadCover: vi.fn(async (f) => {
          callOrder.push(`upload:${f.name}`);
        })
      },
      api
    );

    expect(outcome.ok).toBe(true);
    if (outcome.ok) {
      expect(outcome.result).toEqual({ metadataChanged: true, coverAction: 'upload' });
    }
    expect(callOrder).toEqual(['meta:New Name:New desc', 'upload:combo.png']);
    expect(revoked).toEqual(['blob:mock-cover-1']);
  });

  it('preserves remaining staged cover upload for retry when metadata succeeds but cover upload fails', async () => {
    const { api, revoked } = createMockUrlApi();
    const file = makeImageFile('retry.png');
    let draft = createPlaylistNameDraft({
      initialName: 'Old Name',
      initialDescription: 'Old desc',
      allowDescription: true
    });
    draft = { ...draft, name: 'New Name', description: 'New desc' };
    draft = stageCoverFile(draft, file, api);

    const onsubmit = vi.fn(async () => {});
    const onUploadCover = vi
      .fn(async () => {})
      .mockRejectedValueOnce(new Error('Storage unavailable'))
      .mockResolvedValueOnce(undefined);

    const firstAttempt = await commitPlaylistDraft(draft, { onsubmit, onUploadCover }, api);

    expect(firstAttempt.ok).toBe(false);
    expect(firstAttempt.draft.coverError).toBe('Storage unavailable');
    expect(firstAttempt.draft.error).toBeNull();
    expect(firstAttempt.draft.pendingCover).toEqual({
      kind: 'upload',
      file,
      previewUrl: 'blob:mock-cover-1'
    });
    expect(firstAttempt.draft.baselineName).toBe('New Name');
    expect(firstAttempt.draft.baselineDescription).toBe('New desc');
    expect(canSavePlaylistDraft(firstAttempt.draft)).toBe(true);
    expect(revoked).toEqual([]);
    expect(onsubmit).toHaveBeenCalledTimes(1);
    expect(onUploadCover).toHaveBeenCalledTimes(1);

    // Retrying should only retry the failed cover upload without re-calling onsubmit.
    const retryAttempt = await commitPlaylistDraft(
      firstAttempt.draft,
      { onsubmit, onUploadCover },
      api
    );

    expect(retryAttempt.ok).toBe(true);
    expect(onsubmit).toHaveBeenCalledTimes(1);
    expect(onUploadCover).toHaveBeenCalledTimes(2);
    expect(revoked).toEqual(['blob:mock-cover-1']);
  });

  it('preserves staged cover removal for retry when metadata succeeds but cover deletion fails', async () => {
    const { api } = createMockUrlApi();
    let draft = createPlaylistNameDraft({
      initialName: 'Old Name',
      initialDescription: '',
      allowDescription: true
    });
    draft = { ...draft, name: 'New Name' };
    draft = stageCoverRemoval(draft, api);

    const onsubmit = vi.fn(async () => {});
    const onRemoveCover = vi
      .fn(async () => {})
      .mockRejectedValueOnce(new Error('Delete failed'))
      .mockResolvedValueOnce(undefined);

    const firstAttempt = await commitPlaylistDraft(draft, { onsubmit, onRemoveCover }, api);

    expect(firstAttempt.ok).toBe(false);
    expect(firstAttempt.draft.coverError).toBe('Delete failed');
    expect(firstAttempt.draft.pendingCover).toEqual({ kind: 'remove' });
    expect(canSavePlaylistDraft(firstAttempt.draft)).toBe(true);

    const retryAttempt = await commitPlaylistDraft(
      firstAttempt.draft,
      { onsubmit, onRemoveCover },
      api
    );

    expect(retryAttempt.ok).toBe(true);
    expect(onsubmit).toHaveBeenCalledTimes(1);
    expect(onRemoveCover).toHaveBeenCalledTimes(2);
  });

  it('skips cover commit and preserves all edits when metadata save fails', async () => {
    const { api, revoked } = createMockUrlApi();
    const file = makeImageFile('preserved.png');
    let draft = createPlaylistNameDraft({
      initialName: 'Old Name',
      initialDescription: '',
      allowDescription: true
    });
    draft = { ...draft, name: 'Duplicate Name' };
    draft = stageCoverFile(draft, file, api);

    const onsubmit = vi.fn(async () => {
      throw new Error('A playlist with that name already exists.');
    });
    const onUploadCover = vi.fn(async () => {});

    const outcome = await commitPlaylistDraft(draft, { onsubmit, onUploadCover }, api);

    expect(outcome.ok).toBe(false);
    expect(outcome.draft.error).toBe('A playlist with that name already exists.');
    expect(outcome.draft.pendingCover).toEqual({
      kind: 'upload',
      file,
      previewUrl: 'blob:mock-cover-1'
    });
    expect(onUploadCover).not.toHaveBeenCalled();
    expect(revoked).toEqual([]);
  });

  it('stays compatible with playlist creation sheets that omit cover props', async () => {
    let draft = createPlaylistNameDraft({
      initialName: '',
      initialDescription: '',
      allowDescription: false
    });
    expect(canSavePlaylistDraft(draft)).toBe(false);

    draft = { ...draft, name: 'Road Trip' };
    expect(canSavePlaylistDraft(draft)).toBe(true);

    const onsubmit = vi.fn(async () => {});
    const outcome = await commitPlaylistDraft(draft, { onsubmit });

    expect(outcome.ok).toBe(true);
    expect(onsubmit).toHaveBeenCalledWith('Road Trip', undefined);
  });
});

describe('PlaylistNameSheet SSR', () => {
  it('renders cleanly without cover props for playlist creation callers', () => {
    const { body } = render(PlaylistNameSheet, {
      props: {
        open: false,
        title: 'New Playlist',
        actionLabel: 'Create',
        onsubmit: async () => {}
      }
    });
    expect(body).toBeTypeOf('string');
  });

  it('renders cleanly with cover props for playlist edit callers', () => {
    const { body } = render(PlaylistNameSheet, {
      props: {
        open: false,
        title: 'Edit Playlist',
        actionLabel: 'Save',
        initialName: 'Late Night Vinyl',
        allowDescription: true,
        initialDescription: 'Ambient sessions',
        coverUrl: '/api/playlists/42/cover?v=1',
        onUploadCover: async () => {},
        onRemoveCover: async () => {},
        onsubmit: async () => {}
      }
    });
    expect(body).toBeTypeOf('string');
  });
});
