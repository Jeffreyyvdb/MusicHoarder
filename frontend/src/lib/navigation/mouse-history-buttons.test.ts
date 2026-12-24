import { afterEach, describe, expect, it, vi } from 'vitest';
import { installMouseHistoryButtons } from './mouse-history-buttons.ts';

function setup(vendor: string) {
  const target = new EventTarget();
  const history = { back: vi.fn(), forward: vi.fn() };
  vi.stubGlobal('window', target);
  vi.stubGlobal('history', history);
  vi.stubGlobal('navigator', { vendor });
  const uninstall = installMouseHistoryButtons();
  const press = (button: number) => {
    const events = ['mouseup', 'auxclick'].map((type) =>
      Object.assign(new Event(type, { cancelable: true }), { button })
    );
    for (const event of events) target.dispatchEvent(event);
    return events.map((event) => event.defaultPrevented);
  };
  return { history, press, uninstall };
}

afterEach(() => vi.unstubAllGlobals());

describe('mouse Back and Forward buttons', () => {
  it('walk the history once in Safari, without activating what is under the pointer', () => {
    const { history, press } = setup('Apple Computer, Inc.');
    expect(press(3)).toEqual([true, true]);
    expect(history.back).toHaveBeenCalledTimes(1);
    expect(history.forward).not.toHaveBeenCalled();
    expect(press(4)).toEqual([true, true]);
    expect(history.forward).toHaveBeenCalledTimes(1);
    expect(history.back).toHaveBeenCalledTimes(1);
  });

  it('leave the left, middle and right buttons alone', () => {
    const { history, press } = setup('Apple Computer, Inc.');
    for (const button of [0, 1, 2]) expect(press(button)).toEqual([false, false]);
    expect(history.back).not.toHaveBeenCalled();
    expect(history.forward).not.toHaveBeenCalled();
  });

  it.each(['Google Inc.', ''])('are left to a browser that navigates itself (%j)', (vendor) => {
    const { history, press } = setup(vendor);
    expect(press(3)).toEqual([false, false]);
    expect(history.back).not.toHaveBeenCalled();
  });

  it('stop once uninstalled', () => {
    const { history, press, uninstall } = setup('Apple Computer, Inc.');
    uninstall?.();
    press(3);
    expect(history.back).not.toHaveBeenCalled();
  });
});
