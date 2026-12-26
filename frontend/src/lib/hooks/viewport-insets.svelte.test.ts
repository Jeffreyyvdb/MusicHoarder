import { afterEach, describe, expect, it, vi } from 'vitest';
import { installBottomInsetTracker } from './viewport-insets.svelte';

/** The tracker exists for browser bottom chrome (Chrome Android's address bar). */
function stubBrowser({ innerHeight, visualHeight }: { innerHeight: number; visualHeight: number }) {
  const vv = Object.assign(new EventTarget(), { height: visualHeight, offsetTop: 0 });
  const setProperty = vi.fn();
  const removeProperty = vi.fn();
  const win = Object.assign(new EventTarget(), { innerHeight, visualViewport: vv });
  vi.stubGlobal('window', win);
  vi.stubGlobal('document', { documentElement: { style: { setProperty, removeProperty } } });
  vi.stubGlobal('navigator', {});
  return { vv, win, setProperty, removeProperty };
}

afterEach(() => vi.unstubAllGlobals());

describe('installBottomInsetTracker', () => {
  it('publishes the browser bottom chrome in a browser tab and clears it on cleanup', () => {
    // 852px layout viewport, 796px visible: a 56px bottom address bar.
    const { vv, setProperty, removeProperty } = stubBrowser({
      innerHeight: 852,
      visualHeight: 796
    });

    const cleanup = installBottomInsetTracker();
    expect(setProperty).toHaveBeenLastCalledWith('--mh-vv-bottom', '56px');

    vv.height = 852;
    vv.dispatchEvent(new Event('resize'));
    expect(setProperty).toHaveBeenLastCalledWith('--mh-vv-bottom', '0px');

    cleanup();
    expect(removeProperty).toHaveBeenCalledWith('--mh-vv-bottom');
  });

  it('writes nothing while there is no browser chrome, since writing restyles the whole page', () => {
    const { vv, setProperty } = stubBrowser({ innerHeight: 852, visualHeight: 852 });

    installBottomInsetTracker();
    vv.dispatchEvent(new Event('scroll'));
    expect(setProperty).not.toHaveBeenCalled();

    vv.height = 796;
    vv.dispatchEvent(new Event('resize'));
    vv.dispatchEvent(new Event('scroll'));
    expect(setProperty).toHaveBeenCalledExactlyOnceWith('--mh-vv-bottom', '56px');
  });
});
