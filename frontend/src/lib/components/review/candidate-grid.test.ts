import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import CandidateGrid from './CandidateGrid.svelte';

describe('CandidateGrid', () => {
  it('renders LoadErrorState as a grouped-list row without outer section wrapper in rows layout on error', () => {
    const { body } = render(CandidateGrid, {
      props: {
        layout: 'rows',
        candidates: [],
        pickedKey: null,
        error: '503 Service Unavailable',
        onretry: vi.fn(),
        onpick: vi.fn()
      }
    });

    expect(body).toContain('role="alert"');
    expect(body).toContain("Couldn't load candidates");
    expect(body).toContain('503 Service Unavailable');
    expect(body).toContain('Retry');
    expect(body).not.toContain('No fingerprint matches');
    // grouped={false} omits the outer GroupedList.Section wrapper (which renders a <section>).
    expect(body).not.toContain('<section');
  });

  it('renders LoadErrorState as a banner in cards layout on error', () => {
    const { body } = render(CandidateGrid, {
      props: {
        layout: 'cards',
        candidates: [],
        pickedKey: null,
        error: 'Gateway timeout',
        onretry: vi.fn(),
        onpick: vi.fn()
      }
    });

    expect(body).toContain('role="alert"');
    expect(body).toContain("Couldn't load candidates");
    expect(body).toContain('Gateway timeout');
    expect(body).toContain('Retry');
    expect(body).not.toContain('No fingerprint matches');
  });

  it('keeps LoadErrorState visible with Retry disabled while retrying', () => {
    for (const layout of ['rows', 'cards'] as const) {
      const { body } = render(CandidateGrid, {
        props: {
          layout,
          candidates: [],
          pickedKey: null,
          loading: true,
          error: 'Temporary outage',
          onretry: vi.fn(),
          onpick: vi.fn()
        }
      });

      expect(body).toContain('role="alert"');
      expect(body).toContain('Temporary outage');
      expect(body).toMatch(/<button[^>]*disabled[^>]*>[\s\S]*?Retry[\s\S]*?<\/button>/);
      expect(body).not.toContain('Loading candidates');
    }
  });

  it('renders the empty-state copy when there is no error and loading has finished', () => {
    const rowsHtml = render(CandidateGrid, {
      props: {
        layout: 'rows',
        candidates: [],
        pickedKey: null,
        loading: false,
        onpick: vi.fn()
      }
    }).body;
    const cardsHtml = render(CandidateGrid, {
      props: {
        layout: 'cards',
        candidates: [],
        pickedKey: null,
        loading: false,
        onpick: vi.fn()
      }
    }).body;

    expect(rowsHtml).toContain('No fingerprint matches');
    expect(cardsHtml).toContain('No fingerprint matches');
  });

  it('renders the loading indicator when loading without an error', () => {
    const { body } = render(CandidateGrid, {
      props: {
        layout: 'cards',
        candidates: [],
        pickedKey: null,
        loading: true,
        onpick: vi.fn()
      }
    });

    expect(body).toContain('Loading candidates');
    expect(body).not.toContain('No fingerprint matches');
  });
});
