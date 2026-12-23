<script lang="ts">
  import { scrub } from '#lib/chart-scrub.ts';

  // Lightweight hand-rolled SVG line chart (no chart dependency). Plots a sequence of values at
  // evenly-spaced x positions (one per snapshot). Nulls break the line into gaps. Pointer, touch
  // and keyboard navigation share the chart scrub action, while a visually hidden table exposes
  // every snapshot in browse mode.
  interface Props {
    values: (number | null)[];
    labels: string[];
    color?: string;
    format?: (v: number) => string;
    /** Force the y-axis lower bound (e.g. 0 for counts). Defaults to the data min. */
    yMin?: number;
    /** Force the y-axis upper bound (e.g. 100 for percentages). Defaults to the data max. */
    yMax?: number;
    height?: number;
    /** What the series measures (the card title) — names the chart for assistive tech. */
    name?: string;
  }

  let {
    values,
    labels,
    color = 'var(--color-primary, currentColor)',
    format = (v: number) => String(Math.round(v * 100) / 100),
    yMin,
    yMax,
    height = 56,
    name
  }: Props = $props();

  const W = 100; // viewBox width units; svg stretches to container width
  const H = 36; // viewBox height units
  const PAD = 3;

  const present = $derived(values.filter((v): v is number => v != null));
  const hasData = $derived(present.length > 0);
  const firstIndex = $derived(values.findIndex((v) => v != null));
  const lastIndex = $derived(values.reduce<number>((acc, v, i) => (v != null ? i : acc), -1));
  const lo = $derived(yMin ?? (present.length ? Math.min(...present) : 0));
  const hi = $derived(yMax ?? (present.length ? Math.max(...present) : 1));

  function x(i: number): number {
    if (values.length <= 1) return W / 2;
    return PAD + (i / (values.length - 1)) * (W - 2 * PAD);
  }
  function y(v: number): number {
    const span = hi - lo || 1;
    const t = (v - lo) / span;
    return H - PAD - t * (H - 2 * PAD);
  }

  // Build polyline segments, breaking on nulls.
  const segments = $derived.by(() => {
    const segs: { x: number; y: number }[][] = [];
    let cur: { x: number; y: number }[] = [];
    values.forEach((v, i) => {
      if (v == null) {
        if (cur.length) segs.push(cur);
        cur = [];
      } else {
        cur.push({ x: x(i), y: y(v) });
      }
    });
    if (cur.length) segs.push(cur);
    return segs;
  });

  let active = $state<number | null>(null);

  const chartLabel = $derived(name ? `${name} over time` : 'Trend over time');
  const activeValue = $derived(active != null ? values[active] : null);
  const isActive = $derived(active != null && activeValue != null);
  const shownIndex = $derived(isActive && active != null ? active : lastIndex);
  const shownValue = $derived(shownIndex >= 0 ? values[shownIndex] : null);
  const shownLabel = $derived(
    shownIndex >= 0 ? labels[shownIndex] || `Point ${shownIndex + 1}` : ''
  );
  const valueNow = $derived(shownIndex);

  function pointLabel(i: number, v: number): string {
    return `${labels[i] ?? `Point ${i + 1}`}: ${format(v)}`;
  }

  const valueText = $derived.by(() => {
    if (active != null && activeValue != null) {
      return pointLabel(active, activeValue);
    }
    const latestValue = lastIndex >= 0 ? values[lastIndex] : null;
    if (latestValue != null) {
      return `${chartLabel}. Latest ${pointLabel(lastIndex, latestValue)}. Use arrow keys to inspect snapshots.`;
    }
    return chartLabel;
  });

  const isSelectable = (i: number) => values[i] != null;
</script>

{#snippet svgMarks()}
  <svg
    viewBox="0 0 {W} {H}"
    preserveAspectRatio="none"
    class="h-full w-full overflow-visible"
    aria-hidden="true"
  >
    {#each segments as seg, si (si)}
      <polyline
        points={seg.map((p) => `${p.x},${p.y}`).join(' ')}
        fill="none"
        stroke={color}
        stroke-width="0.8"
        stroke-linecap="round"
        stroke-linejoin="round"
        vector-effect="non-scaling-stroke"
      />
    {/each}
    {#each values as v, i (i)}
      {#if v != null}
        <circle
          cx={x(i)}
          cy={y(v)}
          r={active === i ? 1.8 : 1.1}
          fill={color}
          vector-effect="non-scaling-stroke"
        />
      {/if}
    {/each}
  </svg>
{/snippet}

{#if hasData}
  <div class="flex flex-col gap-1">
    <div class="min-h-10" aria-hidden="true">
      {#if shownValue != null}
        <p class="text-footnote text-muted-foreground truncate md:text-xs">
          {isActive ? shownLabel : `Latest · ${shownLabel}`}
        </p>
        <p class="text-subheadline font-semibold tabular-nums md:text-sm">
          {format(shownValue)}
        </p>
      {/if}
    </div>

    <div
      class="focus-visible:ring-ring relative w-full cursor-crosshair touch-pan-y rounded-sm select-none focus-visible:ring-2 focus-visible:outline-hidden"
      style="height: {height}px"
      role="slider"
      tabindex="0"
      aria-label={chartLabel}
      aria-orientation="horizontal"
      aria-valuemin={firstIndex}
      aria-valuemax={lastIndex}
      aria-valuenow={valueNow}
      aria-valuetext={valueText}
      use:scrub={{
        count: values.length,
        index: active,
        onchange: (i) => (active = i),
        isSelectable,
        clearOnBlur: true
      }}
    >
      {@render svgMarks()}
    </div>
  </div>

  <table class="sr-only">
    <caption>{chartLabel}</caption>
    <thead>
      <tr>
        <th scope="col">Snapshot</th>
        <th scope="col">{name ?? 'Value'}</th>
      </tr>
    </thead>
    <tbody>
      {#each values as v, i (i)}
        <tr>
          <th scope="row">{labels[i] ?? `Point ${i + 1}`}</th>
          <td>{v != null ? format(v) : 'No data'}</td>
        </tr>
      {/each}
    </tbody>
  </table>
{:else}
  <div
    class="relative w-full"
    style="height: {height}px"
    role="img"
    aria-label={`${chartLabel}: no data`}
  >
    {@render svgMarks()}
  </div>
{/if}
