<script lang="ts">
  import { Minus, Plus } from '@lucide/svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import StreamingQualitySection from '#lib/components/settings/StreamingQualitySection.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import { PREAMP_MAX_DB, PREAMP_MIN_DB, type NormalizationMode } from '#lib/audio/replay-gain.ts';
  import { CROSSFADE_MAX_SECONDS, CROSSFADE_MIN_SECONDS } from '#lib/audio/transitions.ts';
  import { playbackSettingsStore } from '#lib/stores/playback-settings.svelte.ts';
  import { cn } from '#lib/utils.ts';

  const MODES: readonly { value: NormalizationMode; label: string }[] = [
    { value: 'auto', label: 'Auto' },
    { value: 'track', label: 'Track' },
    { value: 'album', label: 'Album' }
  ];

  const preampLabel = $derived.by(() => {
    const value = playbackSettingsStore.untaggedPreampDb;
    const sign = value > 0 ? '+' : '';
    return `${sign}${value.toFixed(1)} dB`;
  });

  const crossfadeLabel = $derived.by(() => {
    const seconds = playbackSettingsStore.crossfadeSeconds;
    return seconds === 0 ? 'Off' : `${seconds}s`;
  });

  const disabled = $derived(!playbackSettingsStore.enabled);
  const atMinPreamp = $derived(playbackSettingsStore.untaggedPreampDb <= PREAMP_MIN_DB);
  const atMaxPreamp = $derived(playbackSettingsStore.untaggedPreampDb >= PREAMP_MAX_DB);
  const atMinCrossfade = $derived(playbackSettingsStore.crossfadeSeconds <= CROSSFADE_MIN_SECONDS);
  const atMaxCrossfade = $derived(playbackSettingsStore.crossfadeSeconds >= CROSSFADE_MAX_SECONDS);
  const crossfadeOff = $derived(playbackSettingsStore.crossfadeSeconds === 0);
</script>

<StreamingQualitySection />

<GroupedList.Section
  headingLevel={2}
  header="Transitions"
  footer="Gapless playback preloads the next track automatically. Crossfade blends tracks smoothly and is skipped for repeat-one or tracks shorter than twice the fade."
>
  <div
    data-slot="grouped-list-row"
    class="after:bg-separator relative flex min-h-14 w-full flex-wrap items-center justify-between gap-3 px-4 py-2.5 after:absolute after:right-0 after:bottom-0 after:left-4 after:h-(--hairline) last:after:hidden"
  >
    <div class="flex min-w-0 flex-1 flex-col justify-center py-0.5">
      <span class="text-body text-foreground md:text-sm">Crossfade</span>
      <span class="text-subheadline text-muted-foreground md:text-xs">
        Overlap outgoing and incoming tracks between songs
      </span>
    </div>

    <div class="bg-secondary inline-flex shrink-0 items-center rounded-lg p-0.5">
      <button
        type="button"
        aria-label="Decrease crossfade duration"
        disabled={atMinCrossfade}
        onclick={() => playbackSettingsStore.stepCrossfadeSeconds(-1)}
        class="text-foreground enabled:hover:bg-card focus-visible:ring-ring flex size-8 cursor-pointer items-center justify-center rounded-md transition-colors duration-150 focus-visible:ring-2 focus-visible:outline-none disabled:cursor-not-allowed disabled:opacity-40 pointer-coarse:size-10"
      >
        <Minus class="size-4" aria-hidden="true" />
      </button>
      <span
        data-testid="crossfade-duration-value"
        aria-live="polite"
        class="text-foreground min-w-[3.75rem] px-2.5 text-center text-sm font-medium tabular-nums select-none"
      >
        {crossfadeLabel}
      </span>
      <button
        type="button"
        aria-label="Increase crossfade duration"
        disabled={atMaxCrossfade}
        onclick={() => playbackSettingsStore.stepCrossfadeSeconds(1)}
        class="text-foreground enabled:hover:bg-card focus-visible:ring-ring flex size-8 cursor-pointer items-center justify-center rounded-md transition-colors duration-150 focus-visible:ring-2 focus-visible:outline-none disabled:cursor-not-allowed disabled:opacity-40 pointer-coarse:size-10"
      >
        <Plus class="size-4" aria-hidden="true" />
      </button>
    </div>
  </div>

  <SwitchRow
    label="Keep album tracks gapless"
    sublabel="Skip crossfade between consecutive tracks from the same album"
    checked={playbackSettingsStore.preserveAlbumGapless}
    disabled={crossfadeOff}
    onCheckedChange={(checked) => playbackSettingsStore.setPreserveAlbumGapless(checked)}
  />
</GroupedList.Section>

<GroupedList.Section
  headingLevel={2}
  header="Loudness normalization"
  footer="Auto applies album gain when playing an album in order and track gain during shuffle or radio."
>
  <SwitchRow
    label="Loudness normalization"
    sublabel="Match volume across tracks using ReplayGain and R128 tags"
    checked={playbackSettingsStore.enabled}
    onCheckedChange={(checked) => playbackSettingsStore.setEnabled(checked)}
  />

  <div
    data-slot="grouped-list-row"
    class="after:bg-separator relative flex min-h-14 w-full flex-wrap items-center justify-between gap-3 px-4 py-2.5 after:absolute after:right-0 after:bottom-0 after:left-4 after:h-(--hairline) last:after:hidden"
  >
    <span
      id="normalization-mode-label"
      class={cn('text-body md:text-sm', disabled ? 'text-muted-foreground-dim' : 'text-foreground')}
    >
      Normalization mode
    </span>
    <div
      role="radiogroup"
      aria-labelledby="normalization-mode-label"
      aria-disabled={disabled ? 'true' : undefined}
      class="bg-secondary inline-flex shrink-0 items-center rounded-lg p-0.5"
    >
      {#each MODES as option (option.value)}
        {@const active = playbackSettingsStore.mode === option.value}
        <button
          type="button"
          role="radio"
          aria-checked={active}
          {disabled}
          onclick={() => playbackSettingsStore.setMode(option.value)}
          class={cn(
            'focus-visible:ring-ring min-h-8 cursor-pointer rounded-md px-3.5 py-1 text-sm font-medium transition-all duration-150 focus-visible:ring-2 focus-visible:outline-none disabled:cursor-not-allowed disabled:opacity-40 pointer-coarse:min-h-10',
            active
              ? 'bg-card text-foreground shadow-xs'
              : cn('text-muted-foreground', !disabled && 'hover:text-foreground')
          )}
        >
          {option.label}
        </button>
      {/each}
    </div>
  </div>

  <SwitchRow
    label="Prevent clipping"
    sublabel="Limit gain using peak metadata to avoid distortion"
    checked={playbackSettingsStore.preventClipping}
    {disabled}
    onCheckedChange={(checked) => playbackSettingsStore.setPreventClipping(checked)}
  />
</GroupedList.Section>

<GroupedList.Section
  headingLevel={2}
  header="Untagged tracks"
  footer="Scaling runs locally in your browser or mobile app with no extra server bandwidth."
>
  <div
    data-slot="grouped-list-row"
    class="relative flex min-h-14 w-full flex-wrap items-center justify-between gap-3 px-4 py-2.5"
  >
    <div class="flex min-w-0 flex-1 flex-col justify-center py-0.5">
      <span
        class={cn(
          'text-body md:text-sm',
          disabled ? 'text-muted-foreground-dim' : 'text-foreground'
        )}
      >
        Fallback pre-amp
      </span>
      <span
        class={cn(
          'text-subheadline md:text-xs',
          disabled ? 'text-muted-foreground-dim' : 'text-muted-foreground'
        )}
      >
        Applied to tracks without ReplayGain or R128 tags
      </span>
    </div>

    <div class="bg-secondary inline-flex shrink-0 items-center rounded-lg p-0.5">
      <button
        type="button"
        aria-label="Decrease fallback pre-amp"
        disabled={disabled || atMinPreamp}
        onclick={() => playbackSettingsStore.stepUntaggedPreamp(-1)}
        class="text-foreground enabled:hover:bg-card focus-visible:ring-ring flex size-8 cursor-pointer items-center justify-center rounded-md transition-colors duration-150 focus-visible:ring-2 focus-visible:outline-none disabled:cursor-not-allowed disabled:opacity-40 pointer-coarse:size-10"
      >
        <Minus class="size-4" aria-hidden="true" />
      </button>
      <span
        data-testid="fallback-preamp-value"
        aria-live="polite"
        class={cn(
          'min-w-[4.75rem] px-2.5 text-center text-sm font-medium tabular-nums select-none',
          disabled ? 'text-muted-foreground-dim' : 'text-foreground'
        )}
      >
        {preampLabel}
      </span>
      <button
        type="button"
        aria-label="Increase fallback pre-amp"
        disabled={disabled || atMaxPreamp}
        onclick={() => playbackSettingsStore.stepUntaggedPreamp(1)}
        class="text-foreground enabled:hover:bg-card focus-visible:ring-ring flex size-8 cursor-pointer items-center justify-center rounded-md transition-colors duration-150 focus-visible:ring-2 focus-visible:outline-none disabled:cursor-not-allowed disabled:opacity-40 pointer-coarse:size-10"
      >
        <Plus class="size-4" aria-hidden="true" />
      </button>
    </div>
  </div>
</GroupedList.Section>
