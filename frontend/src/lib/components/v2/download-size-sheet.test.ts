import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';

vi.mock('#lib/components/ui/bottom-sheet/index.ts', () => ({
  Root: (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  }
}));

let picksQuality = false;
let qualityReads: (string | number)[] = [];
vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    get picksQuality() {
      return picksQuality;
    },
    get quality() {
      return qualityReads.length > 0 ? qualityReads.shift()! : 320;
    },
    sizeOf: (_: unknown, quality: string | number) => (quality === 320 ? 33 : 112) * 1024 ** 3
  }
}));

import DownloadSizeSheet from '#lib/components/v2/DownloadSizeSheet.svelte';

const GB = 1024 ** 3;

function sheet(freeBytes: number | null) {
  const songs = [1, 2, 3].map((id) => ({ id }) as ApiSong);
  return render(DownloadSizeSheet, {
    props: {
      open: true,
      title: 'Favourites',
      plan: { songs, bytes: 112 * GB },
      freeBytes,
      onDownload: () => {}
    }
  }).body;
}

describe('DownloadSizeSheet', () => {
  it('shows the size and the room left before anything is downloaded', () => {
    const body = sheet(139 * GB);
    expect(body).toContain('About 112 GB');
    expect(body).toContain('3 songs to download');
    expect(body).toContain('139 GB free.');
    expect(body).not.toContain('Download what fits');
  });

  it('warns when the songs do not fit', () => {
    const body = sheet(50 * GB);
    expect(body).toContain('only 50 GB free');
    expect(body).toContain('Download what fits');
  });

  it('leaves the free space out when the app does not report it', () => {
    expect(sheet(null)).not.toContain('free');
  });

  it('offers each quality with its size, counts the picked one, and hides the default switch', () => {
    picksQuality = true;
    qualityReads = [];
    const body = sheet(50 * GB);
    picksQuality = false;
    expect(body).toContain('About 33 GB');
    expect(body).toContain('112 GB');
    expect(body).toMatch(/aria-checked="true"[^>]*data-download-quality="320"/);
    expect(body).not.toContain('Download what fits');
    expect(body).not.toContain('Use for future downloads');
  });

  it('shows the off-by-default switch row when picked differs from the global default', () => {
    picksQuality = true;
    qualityReads = [192, 'original', 'original'];
    const body = sheet(50 * GB);
    picksQuality = false;
    qualityReads = [];
    expect(body).toContain('Use for future downloads');
    expect(body).toContain('Updates Settings > Downloads');
    expect(body).toContain('aria-label="Use for future downloads"');
    expect(body).toMatch(/role="switch"[^>]*aria-checked="false"/);
  });
});
