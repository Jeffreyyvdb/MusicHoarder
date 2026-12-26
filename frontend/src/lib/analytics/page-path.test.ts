import { readdirSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { PAGE_ROUTES, pageKey, pagePath, pageUrl, referrerUrl } from './page-path.ts';

describe('pagePath', () => {
  it('knows every page of the app', () => {
    const routes = readdirSync(join(import.meta.dirname, '../../routes'), {
      recursive: true,
      encoding: 'utf8'
    })
      .filter((file) => file.endsWith('+page.svelte'))
      .map((file) => {
        const parts = file.split('/').slice(0, -1);
        const path = parts
          .filter((part) => !part.startsWith('('))
          .map((part) => part.replace(/^\[(.+)\]$/, ':$1'));
        return `/${path.join('/')}`;
      })
      // The probe pages answer 404 outside `vite dev`, so no visit to one is ever counted.
      .filter((route) => !route.startsWith('/dev/'));
    expect(
      routes.toSorted(),
      'Add the new page to PAGE_ROUTES in page-path.ts, or it is counted as "/other".'
    ).toEqual([...PAGE_ROUTES].toSorted());
  });

  it.each([
    ['https://m.example/share/s3cr3t-token', '/share/:token'],
    ['https://m.example/invite/s3cr3t', '/invite/:token'],
    ['https://m.example/auth/app?token=s3cr3t', '/auth/app'],
    ['/playlists/42', '/playlists/:id'],
    ['/chats/share?url=https://x.example', '/chats/share'],
    ['/chats/9f2c', '/chats/:id'],
    ['/settings?tab=people&person=7', '/settings/people'],
    ['/library?artist=Some%20Artist', '/library/artist'],
    ['/library?artist=Some%20Artist&album=Some%20Album', '/library/album'],
    ['/tracks?f=mh-liked&q=love', '/tracks/favourites'],
    ['/tracks?from=0b7c3f4e&f=mh-liked', '/tracks/shared'],
    ['/tracks?song=12', '/tracks/song'],
    ['/overview/', '/overview'],
    ['/settings?tab=someone@example.com', '/settings'],
    ['/wp-admin/someone', '/other'],
    ['/', '/']
  ])('names %s %s', (url, name) => {
    expect(pagePath(url)).toBe(name);
  });

  it('keeps campaign parameters and nothing else of the query', () => {
    expect(pageUrl('/?utm_source=reddit&q=secret')).toBe('/?utm_source=reddit');
  });

  it('sends only the origin of another site as referrer', () => {
    const origin = 'https://m.example';
    expect(referrerUrl('https://news.example/item?id=1', origin)).toBe('https://news.example/');
    expect(referrerUrl('https://m.example/share/s3cr3t', origin)).toBe('/share/:token');
    expect(referrerUrl('/share/s3cr3t', origin)).toBe('/share/:token');
    expect(referrerUrl('', origin)).toBe('');
  });

  it('tells two albums apart, but not two searches on one page', () => {
    expect(pageKey('/library?album=a')).not.toBe(pageKey('/library?album=b'));
    expect(pageKey('/tracks?q=a')).toBe(pageKey('/tracks?q=ab'));
  });
});
