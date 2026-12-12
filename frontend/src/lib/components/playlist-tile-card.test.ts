import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import PlaylistTileCard from './PlaylistTileCard.svelte';

describe('PlaylistTileCard', () => {
  it('renders cover image, link, and metadata when coverUrl is provided', () => {
    const { body } = render(PlaylistTileCard, {
      props: {
        title: 'Late Night Vibes',
        subtitle: '12.4K followers · 50 tracks',
        coverUrl: 'https://cdn.example.com/cover.jpg',
        href: '/discover?playlist=spotify%3Aabc'
      }
    });

    expect(body).toContain('href="/discover?playlist=spotify%3Aabc"');
    expect(body).toContain('src="https://cdn.example.com/cover.jpg"');
    expect(body).toContain('loading="lazy"');
    expect(body).toContain('crossorigin="anonymous"');
    expect(body).toContain('alt=""');
    expect(body).toContain('Late Night Vibes');
    expect(body).toContain('12.4K followers · 50 tracks');
    expect(body).toContain('bg-muted relative aspect-square');
    expect(body).not.toContain('<button');
    expect(body).not.toContain('role="img"');
  });

  it('renders ListMusic fallback icon when coverUrl is null or omitted', () => {
    const { body } = render(PlaylistTileCard, {
      props: {
        title: 'No Cover Playlist',
        subtitle: '18 tracks',
        coverUrl: null,
        href: '/spotify?tab=playlists&playlist=pl1'
      }
    });

    expect(body).not.toContain('<img');
    expect(body).toContain('lucide-list-music');
    expect(body).toContain('text-muted-foreground size-10');
    expect(body).toContain('aria-hidden="true"');
  });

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

  it('disables the corner action button and renders spinner when isBusy is true', () => {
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
    expect(body).toContain(' disabled=""');
    expect(body).toContain('animate-spin');
    expect(body).not.toContain('lucide-plus');
  });

  it('defaults the playlist title heading to h2 and preserves typography classes', () => {
    const { body } = render(PlaylistTileCard, {
      props: {
        title: 'Discover Mix',
        subtitle: '40 tracks',
        href: '/discover?playlist=mix'
      }
    });

    const h2 = body.match(/<h2\b[^>]*>[\s\S]*?<\/h2>/)?.[0] ?? '';
    expect(h2).toContain('text-subheadline truncate font-medium md:text-sm');
    expect(h2).toContain('Discover Mix');
    expect(body).not.toContain('<h3');
  });

  it('supports explicit headingTag values (h3 and h4)', () => {
    const h3Body = render(PlaylistTileCard, {
      props: {
        title: 'Nested Playlist',
        subtitle: '12 tracks',
        href: '/spotify?playlist=nested',
        headingTag: 'h3'
      }
    }).body;
    expect(h3Body.match(/<h3\b[^>]*>[\s\S]*?<\/h3>/)?.[0] ?? '').toContain('Nested Playlist');
    expect(h3Body).not.toContain('<h2');

    const h4Body = render(PlaylistTileCard, {
      props: {
        title: 'Deep Playlist',
        subtitle: '8 tracks',
        href: '/spotify?playlist=deep',
        headingTag: 'h4'
      }
    }).body;
    expect(h4Body.match(/<h4\b[^>]*>[\s\S]*?<\/h4>/)?.[0] ?? '').toContain('Deep Playlist');
    expect(h4Body).not.toContain('<h2');
  });
});
