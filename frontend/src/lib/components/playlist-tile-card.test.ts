import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import PlaylistTileCard from './PlaylistTileCard.svelte';

describe('PlaylistTileCard', () => {
  it('renders completed check badge and omits action button when completed is true', () => {
    const { body } = render(PlaylistTileCard, {
      props: {
        title: 'Subscribed Mix',
        subtitle: '420 followers',
        href: '/discover?playlist=spotify%3Asub',
        completed: true,
        completedLabel: 'Subscribed',
        onAction: vi.fn(),
        actionAriaLabel: 'Subscribe to Subscribed Mix',
        actionTitle: 'Subscribe'
      }
    });

    expect(body).toContain('role="img"');
    expect(body).toContain('aria-label="Subscribed"');
    expect(body).toContain('bg-primary text-primary-foreground');
    expect(body).toContain('lucide-check');
    expect(body).not.toContain('<button');
  });

  it('renders corner action button as a sibling of the anchor when onAction is provided', () => {
    const { body } = render(PlaylistTileCard, {
      props: {
        title: 'Discover Weekly',
        subtitle: '30 tracks · Spotify',
        coverUrl: 'https://cdn.example.com/dw.jpg',
        href: '/spotify?tab=playlists&playlist=dw',
        onAction: vi.fn(),
        actionAriaLabel: 'Add “Discover Weekly” to the wishlist',
        actionTitle: 'Add to wishlist'
      }
    });

    expect(body).toContain('<button');
    expect(body).toContain('type="button"');
    expect(body).toContain('aria-label="Add “Discover Weekly” to the wishlist"');
    expect(body).toContain('title="Add to wishlist"');
    expect(body).toContain('after:-inset-1.5');
    expect(body).toContain('lucide-plus');
    expect(body).not.toContain(' disabled=""');
    expect(body).not.toContain('animate-spin');

    // Verify sibling structure: the anchor closes before the button opens (no nested interactive controls).
    const anchorCloseIndex = body.indexOf('</a>');
    const buttonOpenIndex = body.indexOf('<button');
    expect(anchorCloseIndex).toBeGreaterThan(-1);
    expect(buttonOpenIndex).toBeGreaterThan(anchorCloseIndex);
  });

  it('marks the corner action button busy without native disabled and renders spinner when isBusy is true', () => {
    const { body } = render(PlaylistTileCard, {
      props: {
        title: 'Syncing Playlist',
        subtitle: '100 followers',
        href: '/discover?playlist=spotify%3Async',
        onAction: vi.fn(),
        actionAriaLabel: 'Subscribe to Syncing Playlist',
        actionTitle: 'Subscribe',
        isBusy: true
      }
    });

    expect(body).toContain('<button');
    expect(body).not.toMatch(/\sdisabled(?:=|\s|>)/);
    expect(body).toContain('aria-disabled="true"');
    expect(body).toContain('aria-busy="true"');
    expect(body).toContain('animate-spin');
    expect(body).not.toContain('lucide-plus');
  });
});
