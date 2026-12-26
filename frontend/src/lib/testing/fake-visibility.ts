import { afterEach, beforeEach, vi } from 'vitest';

type FakeDocument = EventTarget & { visibilityState: 'visible' | 'hidden' };

export function useFakeVisibility() {
  let doc: FakeDocument;

  function setVisibility(state: 'visible' | 'hidden') {
    doc.visibilityState = state;
    doc.dispatchEvent(new Event('visibilitychange'));
  }

  beforeEach(() => {
    vi.useFakeTimers();
    doc = Object.assign(new EventTarget(), { visibilityState: 'visible' as const });
    vi.stubGlobal('document', doc);
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  return setVisibility;
}
