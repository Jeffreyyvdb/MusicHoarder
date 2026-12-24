import { describe, expect, it, vi } from 'vitest';
import { navBack } from './nav-back.svelte';

describe('navBack', () => {
  it("does not let an outgoing nav bar's cleanup wipe the incoming one's action", () => {
    const outgoing = navBack.set(() => {});
    const incoming = vi.fn();
    const clearIncoming = navBack.set(incoming);
    outgoing();
    expect(navBack.current).toBe(incoming);
    clearIncoming();
    expect(navBack.current).toBeNull();
  });
});
