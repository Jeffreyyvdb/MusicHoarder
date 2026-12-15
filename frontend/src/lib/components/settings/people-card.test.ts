import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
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

const HERE = dirname(fileURLToPath(import.meta.url));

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

  it('guards module cache writes, sequences refresh requests, and wires LoadErrorState in both views', () => {
    const src = readFileSync(resolve(HERE, 'PeopleCard.svelte'), 'utf8');

    // Reactive load tracking initialized from module cache
    expect(src).toContain('let hasLoaded = $state(cache !== null);');
    expect(src).toContain('let loadError = $state<string | null>(null);');
    expect(src).toContain('let isRetrying = $state(false);');

    // Guarded cache-sync effect prevents poisoning cache on failed or in-flight cold loads
    expect(src).toContain('if (!hasLoaded || isLoading || loadError !== null) return;');

    // Sequence counter protects refresh() from stale out-of-order responses
    expect(src).toContain('let refreshSeq = 0;');
    expect(src).toContain('const seq = ++refreshSeq;');
    expect(src).toContain('if (seq !== refreshSeq) return;');

    // Failed refresh uses describePeopleError and branches on hasLoaded
    expect(src).toContain("describePeopleError(err, 'Could not load people.')");
    expect(src).toContain('if (hasLoaded) {');
    expect(src).toContain('toast.error(message);');
    expect(src).toContain('loadError = message;');

    // Inline LoadErrorState rendered in both person detail and People list branches
    expect(src).toContain('{:else if !hasLoaded && loadError !== null}');
    expect(src).toContain('title="Couldn’t load this person"');
    expect(src).toContain('title="Couldn’t load people"');
    expect(src).toContain('variant="row"');
    expect(src).toContain('grouped={false}');
    expect(src).toContain('retryLabel="Try again"');
    expect(src).toContain('retrying={isRetrying}');
    expect(src).toContain('announceChannel="people-load-error"');
    expect(src).toContain('onRetry={() => refresh({ retrying: true })}');

    // Missing person copy only renders once hasLoaded is true
    expect(src).toContain('{:else if hasLoaded}');
    expect(src).toContain(
      "footer={hasLoaded ? 'They may have been removed from this server’s list.' : undefined}"
    );
  });
});
