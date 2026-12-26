import type { ApiAction } from './api-actions.ts';

/**
 * Every named event there is, besides the page views and vitals Umami records by itself:
 *
 * - the ones below, sent from the code that knows about them;
 * - what people get done, read off the API calls (`api-actions.ts`), with `-failed` when refused;
 * - each control's own name when it is pressed (`clicks.ts`), such as `MiniPlayer: Next track`.
 *
 * The usage report (`scripts/usage/report.ts`) compares all three with what Umami counted, which is
 * how a feature nobody uses shows up. Never put a value in a name, or personal data in a property.
 */
export const APP_EVENTS = {
  'share-open': 'A shared song or album was opened',
  'share-play': 'A track on a share page was played',
  'search-run': 'A search in the command palette or on the Search page found something',
  'search-no-results': 'A search in the command palette or on the Search page found nothing',
  'app-error': 'A page crashed'
} as const;

export type EventName = keyof typeof APP_EVENTS | ApiAction | `${ApiAction}-failed`;
