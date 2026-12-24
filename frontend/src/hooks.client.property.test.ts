import * as fc from 'fast-check';
import { describe, expect, it, vi } from 'vitest';
import { handleError } from './hooks.client.ts';

const phrasing = fc.constantFrom(
  'Failed to fetch dynamically imported module',
  'error loading dynamically imported module',
  'Importing a module script failed.',
  'TypeError: undefined is not a function',
  'NetworkError when attempting to fetch resource.',
  'Load failed'
);

const thrown = fc
  .tuple(phrasing, fc.string({ maxLength: 40 }), fc.constantFrom('error', 'string', 'object'))
  .map(([words, path, shape]) => {
    const message = `${words}: ${path}`;
    return shape === 'error' ? new Error(message) : shape === 'string' ? message : { message };
  });

vi.mock('#lib/analytics/umami.ts', () => ({ trackEvent: () => {} }));

describe('client error hook (#779)', () => {
  it('answers every error with a message and never loads the page again', async () => {
    await fc.assert(
      fc.property(
        thrown,
        fc.constantFrom('unknown', 'app', 'framework'),
        fc.constantFrom(404, 500, 503),
        (error, kind, status) => {
          const location = {
            href: 'https://music.example/overview',
            reload: vi.fn(),
            assign: vi.fn(),
            replace: vi.fn()
          };
          vi.stubGlobal('location', location);
          vi.stubGlobal('window', { location });

          const answer = handleError({
            kind,
            error,
            status,
            message: 'Internal Error',
            event: {} as never
          } as Parameters<typeof handleError>[0]);

          expect(answer).toBeTruthy();
          expect(location.reload).not.toHaveBeenCalled();
          expect(location.assign).not.toHaveBeenCalled();
          expect(location.replace).not.toHaveBeenCalled();
          expect(location.href).toBe('https://music.example/overview');
        }
      )
    );
  });
});
