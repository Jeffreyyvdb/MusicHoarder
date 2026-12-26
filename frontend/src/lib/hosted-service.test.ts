import { describe, expect, it } from 'vitest';
import { isHostedService } from './hosted-service';

describe('isHostedService', () => {
  it.each([
    ['https://musichoarder.app/tracks', true],
    ['https://www.musichoarder.app/', true],
    ['https://music.example.com/', false],
    ['https://musichoarder.app.example.com/', false],
    ['http://localhost:5173/', false]
  ])('%s -> %s', (url, expected) => {
    expect(isHostedService(new URL(url))).toBe(expected);
  });
});
