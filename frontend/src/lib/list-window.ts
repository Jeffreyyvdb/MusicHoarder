/** The measured shape of a list or grid whose lines are all the same height. */
export type ListGeometry = {
  columns: number;
  /** Top of one line to the top of the next, the gap included. */
  pitch: number;
  gap: number;
};

export type ListWindow = {
  /** Items before this one that share a line with the pinned items. Always mounted. */
  head: number;
  /** The mounted run of items, `[start, end)`. */
  start: number;
  end: number;
  /** Heights of the spacers that stand in for the lines before and after the run; 0 for none. */
  before: number;
  after: number;
};

/** Screens kept mounted above and below the visible one. */
const REACH_SCREENS = 2;

/** The run moves by this many lines at a time, so a scroll does not re-render on every line. */
const STEP_LINES = 4;

/**
 * Which items to mount for a scroll position. `top` is the scroll position measured from the first
 * line after the pinned items (negative above it), `height` the visible height.
 */
export function windowOf(
  count: number,
  pinned: number,
  { columns, pitch, gap }: ListGeometry,
  top: number,
  height: number
): ListWindow {
  if (count <= 0 || columns <= 0 || pitch <= 0) {
    return { head: 0, start: 0, end: 0, before: 0, after: 0 };
  }
  const safeHeight = Math.max(0, height);
  const head = Math.min(count, (columns - (pinned % columns)) % columns);
  const lines = Math.ceil((count - head) / columns);
  const reach = REACH_SCREENS * safeHeight;
  const snap = (line: number) => Math.min(lines, Math.max(0, line * STEP_LINES));
  const last = snap(Math.ceil((top + safeHeight + reach) / pitch / STEP_LINES));
  const first = Math.min(last, snap(Math.floor((top - reach) / pitch / STEP_LINES)));
  const spacer = (n: number) => (n > 0 ? Math.max(0, n * pitch - gap) : 0);
  return {
    head,
    start: head + first * columns,
    end: Math.min(count, head + last * columns),
    before: spacer(first),
    after: spacer(lines - last)
  };
}
