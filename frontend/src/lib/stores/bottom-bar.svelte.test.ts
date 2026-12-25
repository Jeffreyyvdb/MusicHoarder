import { describe, expect, it } from 'vitest';
import { bottomBar } from './bottom-bar.svelte';

/**
 * The bottom slot is claimed from effects, whose mount and cleanup order across two views is not
 * something to rely on — an Inbox detail replaced by the next one mounts the new toolbar before
 * the old one's cleanup runs. Claims are tokens precisely so any order ends in the right state.
 */
describe('bottomBar', () => {
  it('lets the last claim win and restores the previous one on release', () => {
    const toolbar = bottomBar.claim('toolbar');
    const none = bottomBar.claim('none');
    expect(bottomBar.kind).toBe('none');
    none();
    expect(bottomBar.kind).toBe('toolbar');
    toolbar();
    expect(bottomBar.kind).toBe('tabs');
  });

  it('survives releases out of order', () => {
    const first = bottomBar.claim('toolbar');
    const second = bottomBar.claim('toolbar');
    first(); // the outgoing view cleans up after the incoming one has claimed
    expect(bottomBar.kind).toBe('toolbar');
    second();
    expect(bottomBar.kind).toBe('tabs');
  });

  it('treats a second release of the same claim as a no-op', () => {
    const outer = bottomBar.claim('none');
    const inner = bottomBar.claim('toolbar');
    inner();
    inner();
    expect(bottomBar.kind).toBe('none');
    outer();
    expect(bottomBar.kind).toBe('tabs');
  });

  it('rounds and syncs live tab bar height and clears on zero or undefined', () => {
    expect(bottomBar.height).toBeUndefined();
    bottomBar.setTabBarHeight(94.6);
    expect(bottomBar.height).toBe(95);
    bottomBar.setTabBarHeight(95.2);
    expect(bottomBar.height).toBe(95);
    bottomBar.setTabBarHeight(0);
    expect(bottomBar.height).toBeUndefined();
    bottomBar.setTabBarHeight(110);
    expect(bottomBar.height).toBe(110);
    bottomBar.setTabBarHeight(undefined);
    expect(bottomBar.height).toBeUndefined();
  });

  it('prefers the active claim height over tab bar height and restores cleanly on release', () => {
    bottomBar.setTabBarHeight(108);
    expect(bottomBar.kind).toBe('tabs');
    expect(bottomBar.height).toBe(108);

    let inboxHeight: number | undefined = 96;
    const releaseInbox = bottomBar.claim('toolbar', () => inboxHeight);
    expect(bottomBar.kind).toBe('toolbar');
    expect(bottomBar.height).toBe(96);

    inboxHeight = 112;
    expect(bottomBar.height).toBe(112);

    const composerHeight = 140;
    const releaseComposer = bottomBar.claim('toolbar', () => composerHeight);
    expect(bottomBar.height).toBe(140);

    const releaseNone = bottomBar.claim('none');
    expect(bottomBar.kind).toBe('none');
    expect(bottomBar.height).toBeUndefined();

    releaseNone();
    expect(bottomBar.kind).toBe('toolbar');
    expect(bottomBar.height).toBe(140);

    releaseComposer();
    expect(bottomBar.kind).toBe('toolbar');
    expect(bottomBar.height).toBe(112);

    releaseInbox();
    expect(bottomBar.kind).toBe('tabs');
    expect(bottomBar.height).toBe(108);

    bottomBar.setTabBarHeight(undefined);
    expect(bottomBar.height).toBeUndefined();
  });
});
