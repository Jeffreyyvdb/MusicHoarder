import { render } from 'svelte/server';
import { beforeEach, expect, test, vi } from 'vitest';
import type { StreamQuality } from '#lib/playback-quality.ts';

const GB = 1024 ** 3;
const { setQuality, taps, storeState } = vi.hoisted(() => ({
  setQuality: vi.fn(),
  storeState: { qualityReads: [] as StreamQuality[] },
  taps: {
    pick: (_: StreamQuality) => {},
    buttons: [] as (() => void)[],
    switchRow: null as {
      label: string;
      sublabel?: string;
      checked: boolean;
      onCheckedChange: (checked: boolean) => void;
    } | null
  }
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
  default: (_: unknown, props: { onPick: (quality: StreamQuality) => void }) => {
    taps.pick = props.onPick;
  }
}));
vi.mock('#lib/components/settings/SwitchRow.svelte', () => ({
  default: (
    _: unknown,
    props: {
      label: string;
      sublabel?: string;
      checked: boolean;
      onCheckedChange: (checked: boolean) => void;
    }
  ) => {
    taps.switchRow = props;
  }
}));
vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    picksQuality: true,
    get quality(): StreamQuality {
      return storeState.qualityReads.length > 0 ? storeState.qualityReads.shift()! : 'original';
    },
    setQuality,
    sizeOf: (_: unknown, quality: StreamQuality) =>
      (quality === 128 ? 11 : quality === 192 ? 14 : 112) * 1024 ** 3
  }
}));

import DownloadSizeSheet from '#lib/components/v2/DownloadSizeSheet.svelte';

const onDownload = vi.fn();

function renderSheet(initialReads: StreamQuality[] = []) {
  taps.buttons = [];
  taps.switchRow = null;
  storeState.qualityReads = [...initialReads];
  void render(DownloadSizeSheet, {
    props: {
      open: true,
      title: 'Favourites',
      plan: { songs: [], bytes: 112 * GB },
      freeBytes: null,
      onDownload
    }
  }).body;
}

beforeEach(() => {
  setQuality.mockClear();
  onDownload.mockClear();
  renderSheet();
});

test('forgets a quality that was only looked at when cancelled', () => {
  const [, cancel] = taps.buttons;
  taps.pick(128);
  cancel();
  expect(setQuality).not.toHaveBeenCalled();
  expect(onDownload).not.toHaveBeenCalled();
});

test('downloads at the picked quality without overwriting the global default when switch is off', () => {
  expect(taps.switchRow).toBeNull();
  const [download] = taps.buttons;
  taps.pick(128);
  download();
  expect(setQuality).not.toHaveBeenCalled();
  expect(onDownload).toHaveBeenCalledExactlyOnceWith(11 * GB, 128);
});

test('saves the picked quality as global default when Use for future downloads is enabled', () => {
  renderSheet([192, 'original', 'original']);
  expect(taps.switchRow).not.toBeNull();
  expect(taps.switchRow?.label).toBe('Use for future downloads');
  expect(taps.switchRow?.sublabel).toBe('Updates Settings > Downloads');
  expect(taps.switchRow?.checked).toBe(false);

  const [download] = taps.buttons;
  taps.switchRow?.onCheckedChange(true);
  download();
  expect(setQuality).toHaveBeenCalledExactlyOnceWith(192);
  expect(onDownload).toHaveBeenCalledExactlyOnceWith(14 * GB, 192);
});

test('resets the opt-in switch when picking back to the saved default', () => {
  renderSheet([192, 'original', 'original']);
  const [download] = taps.buttons;
  taps.switchRow?.onCheckedChange(true);
  taps.pick('original');
  taps.pick(128);
  download();
  expect(setQuality).not.toHaveBeenCalled();
  expect(onDownload).toHaveBeenCalledExactlyOnceWith(11 * GB, 128);
});

test('does not save default or download when cancelling after enabling Use for future downloads', () => {
  renderSheet([192, 'original', 'original']);
  const [, cancel] = taps.buttons;
  taps.switchRow?.onCheckedChange(true);
  cancel();
  expect(setQuality).not.toHaveBeenCalled();
  expect(onDownload).not.toHaveBeenCalled();
});
