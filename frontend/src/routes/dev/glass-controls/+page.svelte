<!-- The app's switches, sliders, progress bars and segmented controls over colour, for
     perf/src/web/glass-controls-probe.ts. `vite dev` only (+page.ts). -->
<script lang="ts">
  import { AlignLeft, Bold, Timer } from '@lucide/svelte';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import { LinearProgress, Progress } from '#lib/components/ui/progress/index.ts';
  import { SegmentedControl } from '#lib/components/ui/segmented-control/index.ts';
  import * as ToggleGroup from '#lib/components/ui/toggle-group/index.ts';
  import { Toggle } from '#lib/components/ui/toggle/index.ts';
  import VolumeControl from '#lib/components/file-browser/now-playing/VolumeControl.svelte';
  import Scrubber from '#lib/components/file-browser/Scrubber.svelte';
  import { glassSeek } from '#lib/glass/glass-controls.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';

  let wifi = $state(true);
  let small = $state(false);
  let flips = $state(0);
  let view = $state<'day' | 'week' | 'month'>('week');
  let tab = $state<'details' | 'lyrics'>('details');
  let lyrics = $state('synced');
  let bold = $state(false);
  let seeked = $state(-1);
  let playback = $state(0);
  const many = $state(Array.from({ length: 40 }, (_, i) => i % 3 === 0));
</script>

<div
  class="min-h-screen p-10 text-black"
  style="background: linear-gradient(135deg, #ff6b6b 0%, #feca57 25%, #48dbfb 50%, #1dd1a1 75%, #5f27cd 100%)"
>
  <p class="max-w-xl text-lg font-semibold text-black/80">
    Glass controls probe. Lorem ipsum dolor sit amet, consectetur adipiscing elit.
  </p>

  <section class="mt-8 flex items-center gap-8" data-probe="switches">
    <Switch
      bind:checked={wifi}
      onCheckedChange={() => flips++}
      data-probe="switch-a"
      aria-label="Wi-Fi"
    />
    <Switch bind:checked={small} size="sm" data-probe="switch-sm" aria-label="Small" />
    <Switch checked disabled data-probe="switch-disabled" aria-label="Disabled" />
    <form data-probe="form">
      <Switch name="notify" value="yes" data-probe="switch-form" aria-label="Notify" />
    </form>
  </section>
  <p class="mt-2">
    wifi: <span data-probe="wifi">{wifi}</span> · flips: <span data-probe="flips">{flips}</span> ·
    small: <span data-probe="small">{small}</span>
  </p>

  <section class="mt-8 flex max-w-md flex-col gap-6" data-probe="sliders">
    <div data-probe="volume"><VolumeControl /></div>
    <div data-probe="scrubber">
      <Scrubber
        player={playerStore}
        glass={glassSeek}
        isActive={false}
        fallbackDuration={200}
        onSeek={(s) => (seeked = s)}
      />
    </div>
    <p>seeked: <span data-probe="seeked">{seeked}</span></p>
    <Progress value={40} data-probe="progress" aria-label="Import progress" />
    <div data-probe="linear"><LinearProgress value={0.65} label="Release progress" /></div>
  </section>

  <section class="mt-8 flex max-w-md flex-col gap-6">
    <div data-probe="seg">
      <SegmentedControl
        items={[
          { value: 'day', label: 'Day' },
          { value: 'week', label: 'Week', count: 3 },
          { value: 'month', label: 'Month' }
        ]}
        bind:value={view}
        label="Range"
        role="radiogroup"
      />
    </div>
    <div data-probe="tabs">
      <SegmentedControl
        items={[
          { value: 'details', label: 'Details' },
          { value: 'lyrics', label: 'Lyrics' }
        ]}
        bind:value={tab}
        label="Song"
        idPrefix="probe-song"
      />
    </div>
    <div data-probe="group">
      <ToggleGroup.Root
        type="single"
        size="sm"
        variant="segmented"
        value={lyrics}
        onValueChange={(v) => {
          if (v) lyrics = v;
        }}
      >
        <ToggleGroup.Item value="synced" aria-label="Synced">
          <Timer class="size-3" />
          Synced
        </ToggleGroup.Item>
        <ToggleGroup.Item value="plain" aria-label="Plain">
          <AlignLeft class="size-3" />
          Plain
        </ToggleGroup.Item>
      </ToggleGroup.Root>
    </div>
    <div data-probe="toggle-wrap">
      <Toggle bind:pressed={bold} aria-label="Bold" data-probe="toggle"><Bold /></Toggle>
    </div>
  </section>
  <p class="mt-2">
    view: <span data-probe="view">{view}</span> · tab: <span data-probe="tab">{tab}</span> · lyrics:
    <span data-probe="lyrics">{lyrics}</span> · bold: <span data-probe="bold">{bold}</span>
  </p>

  <section class="mt-8 grid max-w-2xl grid-cols-8 gap-4" data-probe="many">
    {#each many as _, i (i)}
      <Switch bind:checked={many[i]} aria-label="Setting {i + 1}" />
    {/each}
  </section>
  <section class="mt-8 grid gap-2">
    <input
      type="range"
      aria-label="Playback position"
      min="0"
      max="1"
      step="any"
      bind:value={playback}
    />
    <div
      aria-hidden="true"
      data-probe="playback"
      class="relative h-4 w-[400px]"
      {@attach glassSeek(() => playback)}
    ></div>
  </section>
</div>
