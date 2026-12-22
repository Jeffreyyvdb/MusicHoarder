<script lang="ts">
  import type { ShareDailyPoint } from '#lib/api-client.ts';
  import { scrub } from '#lib/chart-scrub.ts';
  import { countLabel, dayLabel, niceMax, peakDay, sumDaily } from '#lib/share-stats.ts';
  import { cn } from '#lib/utils.ts';

  // Opens per day, as columns: one series, so no legend — the section header names it. The marks
  // follow the chart rules the Stats bars do: the accent for the data and nothing else, bars capped
  // at 24px with a 4px rounded top and a square foot on one hairline baseline, 2px of surface
  // between neighbours, a recessive axis with one round tick.
  //
  // The hover layer is a readout line over the plot rather than a floating tooltip (iOS Health's
  // pattern): at rest it names the busiest day, and while a pointer hovers, a finger scrubs or ←/→
  // steps through the days, it shows that day — so nothing ever covers the controls above the chart
  // or runs off a phone's edge. Every figure is also in the visually hidden table after the plot.

  type Props = { daily: ShareDailyPoint[]; class?: string };
  const { daily, class: className }: Props = $props();

  const top = $derived(niceMax(Math.max(0, ...daily.map((d) => d.views))));
  const total = $derived(sumDaily(daily));
  const peak = $derived(peakDay(daily));

  let active = $state<number | null>(null);

  const summary = $derived(
    `Opens per day over ${countLabel(daily.length, 'day', 'days')}: ${countLabel(total.views, 'open', 'opens')}` +
      (peak ? `, most on ${dayLabel(peak.date)} with ${peak.views.toLocaleString()}.` : '.')
  );

  const hovered = $derived(active != null ? daily[active] : null);
  const shown = $derived(hovered ?? peak);
  const valueText = $derived(
    hovered
      ? `${dayLabel(hovered.date)}: ${countLabel(hovered.views, 'open', 'opens')}, ${countLabel(hovered.visitors, 'visitor', 'visitors')}, ${countLabel(hovered.plays, 'play', 'plays')}`
      : summary
  );

  // Three dates under the plot at most: the first, the middle and the last day.
  type Tick = { i: number; align: 'left' | 'center' | 'right' };
  const ticks = $derived.by<Tick[]>(() => {
    if (daily.length === 0) return [];
    if (daily.length === 1) return [{ i: 0, align: 'center' }];
    const out: Tick[] = [
      { i: 0, align: 'left' },
      { i: daily.length - 1, align: 'right' }
    ];
    if (daily.length >= 7)
      out.splice(1, 0, { i: Math.floor((daily.length - 1) / 2), align: 'center' });
    return out;
  });
</script>

<div class={cn('flex flex-col gap-1.5', className)}>
  <!-- The readout: the hovered day, else the busiest one. -->
  <div class="ml-9 min-h-10">
    {#if shown}
      <p class="text-footnote text-muted-foreground md:text-xs">
        {hovered ? dayLabel(shown.date) : `Busiest day · ${dayLabel(shown.date)}`}
      </p>
      <p class="text-subheadline font-semibold tabular-nums md:text-sm">
        {countLabel(shown.views, 'open', 'opens')}
        <span class="text-muted-foreground font-normal">
          · {countLabel(shown.visitors, 'visitor', 'visitors')} · {countLabel(
            shown.plays,
            'play',
            'plays'
          )}
        </span>
      </p>
    {:else}
      <p class="text-footnote text-muted-foreground md:text-xs">No opens in these days</p>
    {/if}
  </div>

  <div class="flex gap-2">
    <!-- The value axis: one round tick at the top, 0 at the baseline. -->
    <div
      class="text-caption-2 text-muted-foreground md:text-nav-xs flex h-32 w-7 shrink-0 flex-col justify-between text-right tabular-nums"
      aria-hidden="true"
    >
      <span class="-translate-y-1/2">{top.toLocaleString()}</span>
      <span class="translate-y-1/2">0</span>
    </div>

    <div class="relative min-w-0 flex-1">
      <!-- Horizontal slider for focus-mode scrubbing; the table below exposes every day in browse mode. -->
      <div
        role="slider"
        tabindex="0"
        aria-label="Opens per day"
        aria-orientation="horizontal"
        aria-valuemin={0}
        aria-valuemax={Math.max(0, daily.length - 1)}
        aria-valuenow={active ?? 0}
        aria-valuetext={valueText}
        data-scroll-x
        class="focus-visible:ring-ring relative flex h-32 touch-pan-y items-end rounded-sm select-none focus-visible:ring-2 focus-visible:outline-hidden"
        use:scrub={{
          count: daily.length,
          index: active,
          onchange: (i) => (active = i),
          clearOnBlur: true
        }}
      >
        <!-- Gridline at the tick, and the baseline. -->
        <div
          class="bg-separator pointer-events-none absolute inset-x-0 top-0 h-(--hairline)"
          aria-hidden="true"
        ></div>
        <div
          class="bg-separator pointer-events-none absolute inset-x-0 bottom-0 h-(--hairline)"
          aria-hidden="true"
        ></div>

        {#each daily as d, i (d.date)}
          <div class="flex h-full min-w-0 flex-1 items-end justify-center px-px" aria-hidden="true">
            {#if d.views > 0}
              <div
                class={cn(
                  'bg-primary w-full max-w-6 rounded-t-[4px] transition-opacity duration-100',
                  active != null && active !== i && 'opacity-40'
                )}
                style="height: {Math.max(2, (d.views / top) * 100)}%"
              ></div>
            {/if}
          </div>
        {/each}
      </div>
    </div>
  </div>

  <div
    class="text-caption-2 text-muted-foreground md:text-nav-xs relative ml-9 h-4"
    aria-hidden="true"
  >
    {#each ticks as t (t.i)}
      <span
        class={cn(
          'absolute top-0 whitespace-nowrap',
          t.align === 'center' && '-translate-x-1/2',
          t.align === 'right' && '-translate-x-full'
        )}
        style="left: {t.align === 'left'
          ? 0
          : t.align === 'right'
            ? 100
            : ((t.i + 0.5) / daily.length) * 100}%"
      >
        {dayLabel(daily[t.i].date)}
      </span>
    {/each}
  </div>

  <table class="sr-only">
    <caption>Opens, visitors and plays per day</caption>
    <thead>
      <tr>
        <th scope="col">Day</th><th scope="col">Opens</th><th scope="col">Visitors</th><th
          scope="col"
        >
          Plays
        </th>
      </tr>
    </thead>
    <tbody>
      {#each daily as d (d.date)}
        <tr>
          <th scope="row">{dayLabel(d.date)}</th><td>{d.views}</td><td>{d.visitors}</td><td>
            {d.plays}
          </td>
        </tr>
      {/each}
    </tbody>
  </table>
</div>
