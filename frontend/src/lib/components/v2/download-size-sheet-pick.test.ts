import { render } from 'svelte/server';
import { beforeEach, expect, test, vi } from 'vitest';

const GB = 1024 ** 3;
const { setQuality, taps } = vi.hoisted(() => ({
  setQuality: vi.fn(),
  taps: { pick: (_: number) => {}, buttons: [] as (() => void)[] }
}));

vi.mock('#lib/components/ui/bottom-sheet/index.ts', () => ({
  Root: (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  }
}));
vi.mock('#lib/components/ui/button/index.ts', () => ({
  Button: (_: unknown, props: { onclick: () => void }) => taps.buttons.push(props.onclick)
}));
vi.mock('#lib/components/settings/DownloadQualityRows.svelte', () => ({
  default: (_: unknown, props: { onPick: (quality: number) => void }) => {
    taps.pick = props.onPick;
  }
}));
vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    picksQuality: true,
    quality: 'original',
    setQuality,
    sizeOf: (_: unknown, quality: string | number) => (quality === 128 ? 11 : 112) * 1024 ** 3
  }
}));

import DownloadSizeSheet from '#lib/components/v2/DownloadSizeSheet.svelte';

const onDownload = vi.fn();

beforeEach(() => {
  setQuality.mockClear();
  onDownload.mockClear();
  taps.buttons = [];
  void render(DownloadSizeSheet, {
    props: {
      open: true,
      title: 'Favourites',
      plan: { songs: [], bytes: 112 * GB },
      freeBytes: null,
      onDownload
    }
  }).body;
});

test('forgets a quality that was only looked at when cancelled', () => {
  const [, cancel] = taps.buttons;
  taps.pick(128);
  cancel();
  expect(setQuality).not.toHaveBeenCalled();
  expect(onDownload).not.toHaveBeenCalled();
});

test('saves the picked quality when the download starts', () => {
  const [download] = taps.buttons;
  taps.pick(128);
  download();
  expect(setQuality).toHaveBeenCalledWith(128);
  expect(onDownload).toHaveBeenCalledOnce();
});
