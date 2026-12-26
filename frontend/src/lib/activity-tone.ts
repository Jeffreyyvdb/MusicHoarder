import type { ApiOverviewActivity } from '#lib/api-client.ts';

/**
 * Shared colour mapping for `ApiOverviewActivity.kind`. activityTone is the text
 * colour for PipelineLogRow; activityDot is the matching dot for PipelineHomeV2.
 *
 * Colour only for status: a failure is the destructive text token, a review
 * the warning token, and progress (a match, a landed copy) plain text — tint
 * TEXT is kept for things you can tap, so success shows as a tint dot instead
 * (activityDot).
 */
export function activityTone(kind: ApiOverviewActivity['kind']): string {
  switch (kind) {
    case 'failed':
      return 'text-destructive-text';
    case 'review':
      return 'text-warning-text';
    case 'matched':
    case 'added':
      return 'text-foreground';
  }
}

/** The matching status dot (fill) per activity kind. */
export function activityDot(kind: ApiOverviewActivity['kind']): string {
  switch (kind) {
    case 'failed':
      return 'bg-destructive';
    case 'review':
      return 'bg-warning';
    case 'matched':
    case 'added':
      return 'bg-primary';
  }
}
