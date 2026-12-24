import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';

vi.mock('svelte-sonner', () => ({
  toast: Object.assign(vi.fn(), {
    error: vi.fn(),
    success: vi.fn(),
    warning: vi.fn(),
    info: vi.fn()
  })
}));

import PeopleCard from '#lib/components/settings/PeopleCard.svelte';

describe('PeopleCard load error state and guarded cache', () => {
  it('renders loading state on cold SSR mount for list and person detail views without false empty copy', () => {
    const listHtml = render(PeopleCard, { props: { personId: null } }).body;
    expect(listHtml).toContain('Loading people…');
    expect(listHtml).not.toContain('No one yet');

    const detailHtml = render(PeopleCard, { props: { personId: 'friend-1' } }).body;
    expect(detailHtml).toContain('Loading…');
    expect(detailHtml).not.toContain('This person isn’t on this server');
    expect(detailHtml).not.toContain('They may have been removed from this server’s list.');
  });
});
