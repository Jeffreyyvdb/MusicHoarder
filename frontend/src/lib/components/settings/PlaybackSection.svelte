<script lang="ts">
  import { Minus, Plus, RotateCcw } from '@lucide/svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { SegmentedControl } from '#lib/components/ui/segmented-control/index.ts';
  import { resolveSegmentedKeyTarget } from '#lib/components/ui/segmented-control/ids.ts';
  import StreamingQualitySection from '#lib/components/settings/StreamingQualitySection.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import {
    EQUALIZER_BANDS,
    EQUALIZER_MAX_DB,
    EQUALIZER_MIN_DB,
    EQUALIZER_PRESETS,
    EQUALIZER_STEP_DB,
    isFlatEqualizer
  } from '#lib/audio/equalizer.ts';
  import { PREAMP_MAX_DB, PREAMP_MIN_DB, type NormalizationMode } from '#lib/audio/replay-gain.ts';
  import { CROSSFADE_MAX_SECONDS, CROSSFADE_MIN_SECONDS } from '#lib/audio/transitions.ts';
  import { captureFocusHandoff } from '#lib/focus-handoff.ts';
  import { equalizerAvailable, transitionsAvailable } from '#lib/native/native-audio.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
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

  const eqDisabled = $derived(!playbackSettingsStore.equalizerEnabled);
  const eqAlreadyFlat = $derived(
    playbackSettingsStore.equalizerPreset === 'flat' &&
      isFlatEqualizer(playbackSettingsStore.equalizerBands)
  );
  const visiblePresets = $derived(
    EQUALIZER_PRESETS.filter(
      (preset) =>
        preset.id !== 'custom' ||
        playbackSettingsStore.equalizerPreset === 'custom' ||
        playbackSettingsStore.hasCustomEqualizer
    )
  );
  const selectedPresetIndex = $derived(
    visiblePresets.findIndex((preset) => preset.id === playbackSettingsStore.equalizerPreset)
  );
  const presetKeyItems = $derived(visiblePresets.map((preset) => ({ value: preset.id })));

  let resetEqualizerBtn = $state<HTMLButtonElement | null>(null);
  let undoEqualizerBtn = $state<HTMLButtonElement | null>(null);
  let presetButtons: HTMLButtonElement[] = $state([]);
  let decreaseCrossfadeBtn = $state<HTMLButtonElement | null>(null);
  let increaseCrossfadeBtn = $state<HTMLButtonElement | null>(null);
  let decreasePreampBtn = $state<HTMLButtonElement | null>(null);
  let increasePreampBtn = $state<HTMLButtonElement | null>(null);

  function formatBandDb(value: number): string {
    const sign = value > 0 ? '+' : '';
    return Number.isInteger(value) ? `${sign}${value}` : `${sign}${value.toFixed(1)}`;
  }

  function handleBandInput(index: number, event: Event) {
    const input = event.currentTarget as HTMLInputElement;
    playbackSettingsStore.setEqualizerBand(index, Number(input.value));
  }

  function handlePresetKeydown(event: KeyboardEvent) {
    if (eqDisabled) return;
    const target = resolveSegmentedKeyTarget(
      event.key,
      selectedPresetIndex,
      presetKeyItems,
      eqDisabled
    );
    if (target < 0) return;
    const preset = visiblePresets[target];
    if (!preset) return;
    event.preventDefault();
    playbackSettingsStore.setEqualizerPreset(preset.id);
    presetButtons[target]?.focus();
  }

  function handleResetEqualizer() {
    if (eqDisabled || eqAlreadyFlat) return;
    const handoff = captureFocusHandoff(resetEqualizerBtn);
    playbackSettingsStore.resetEqualizer();
    liveAnnouncer.announce('Equalizer reset to Flat');
    void handoff.moveAfterTick([() => presetButtons[selectedPresetIndex], () => presetButtons[0]]);
  }

  function handleUndoEqualizerReset() {
    if (eqDisabled || !playbackSettingsStore.canUndoEqualizerReset) return;
    const handoff = captureFocusHandoff(undoEqualizerBtn);
    playbackSettingsStore.undoEqualizerReset();
    liveAnnouncer.announce('Equalizer reset undone');
    void handoff.moveAfterTick([
      () => resetEqualizerBtn,
      () => presetButtons[selectedPresetIndex],
      () => presetButtons[0]
    ]);
  }

  function handleStepCrossfade(direction: -1 | 1) {
    const activeBtn = direction < 0 ? decreaseCrossfadeBtn : increaseCrossfadeBtn;
    const oppositeBtn = direction < 0 ? increaseCrossfadeBtn : decreaseCrossfadeBtn;
    const handoff = captureFocusHandoff(activeBtn);
    playbackSettingsStore.stepCrossfadeSeconds(direction);
    if (direction < 0 ? atMinCrossfade : atMaxCrossfade) {
      void handoff.moveAfterTick([() => oppositeBtn]);
    }
  }

  function handleStepPreamp(direction: -1 | 1) {
    const activeBtn = direction < 0 ? decreasePreampBtn : increasePreampBtn;
    const oppositeBtn = direction < 0 ? increasePreampBtn : decreasePreampBtn;
    const handoff = captureFocusHandoff(activeBtn);
    playbackSettingsStore.stepUntaggedPreamp(direction);
    if (direction < 0 ? atMinPreamp : atMaxPreamp) {
      void handoff.moveAfterTick([() => oppositeBtn]);
    }
  }
</script>

<StreamingQualitySection />

{#if equalizerAvailable()}
  <GroupedList.Section
    headingLevel={2}
    header="Equalizer"
    footer="10-band ISO graphic equalizer runs locally on your device with automatic headroom compensation to prevent clipping."
  >
    <SwitchRow
      label="Equalizer"
      sublabel="Adjust bass, midrange, and treble across 10 frequency bands"
      checked={playbackSettingsStore.equalizerEnabled}
      onCheckedChange={(checked) => playbackSettingsStore.setEqualizerEnabled(checked)}
    />

    <div
      data-slot="grouped-list-row"
      class="after:bg-separator relative flex w-full flex-col gap-3 px-4 py-3 after:absolute after:right-0 after:bottom-0 after:left-4 after:h-(--hairline) last:after:hidden"
    >
      <div class="flex flex-wrap items-center justify-between gap-2">
        <span
          id="equalizer-preset-label"
          class={cn(
            'text-body md:text-sm',
            eqDisabled ? 'text-muted-foreground-dim' : 'text-foreground'
          )}
        >
          Preset
        </span>
        <div class="flex items-center gap-2">
          {#if playbackSettingsStore.canUndoEqualizerReset}
            <button
              bind:this={undoEqualizerBtn}
              type="button"
              disabled={eqDisabled}
              onclick={handleUndoEqualizerReset}
              class="focus-ring text-primary enabled:hover:bg-secondary inline-flex min-h-8 cursor-pointer items-center rounded-md px-2.5 py-1 text-xs font-medium transition-colors duration-150 disabled:cursor-not-allowed disabled:opacity-40"
            >
              Undo
            </button>
          {/if}
          <button
            bind:this={resetEqualizerBtn}
            type="button"
            disabled={eqDisabled || eqAlreadyFlat}
            onclick={handleResetEqualizer}
            class="focus-ring text-muted-foreground enabled:hover:text-foreground enabled:hover:bg-secondary inline-flex min-h-8 cursor-pointer items-center gap-1.5 rounded-md px-2.5 py-1 text-xs font-medium transition-colors duration-150 disabled:cursor-not-allowed disabled:opacity-40"
          >
            <RotateCcw class="size-3.5" aria-hidden="true" />
            Reset to Flat
          </button>
        </div>
      </div>

      <div
        role="radiogroup"
        aria-labelledby="equalizer-preset-label"
        aria-disabled={eqDisabled ? 'true' : undefined}
        class="flex flex-wrap gap-1.5"
      >
        {#each visiblePresets as preset, i (preset.id)}
          {@const active = i === selectedPresetIndex}
          <button
            bind:this={presetButtons[i]}
            type="button"
            role="radio"
            aria-checked={active}
            tabindex={active || (selectedPresetIndex < 0 && i === 0) ? 0 : -1}
            disabled={eqDisabled}
            onclick={() => playbackSettingsStore.setEqualizerPreset(preset.id)}
            onkeydown={handlePresetKeydown}
            class={cn(
              'focus-ring min-h-8 cursor-pointer rounded-full px-3 py-1 text-xs font-medium transition-all duration-150 disabled:cursor-not-allowed disabled:opacity-40 pointer-coarse:min-h-9',
              active
                ? 'bg-primary text-primary-foreground shadow-xs'
                : cn('bg-secondary text-muted-foreground', !eqDisabled && 'hover:text-foreground')
            )}
          >
            {preset.label}
          </button>
        {/each}
      </div>
    </div>

    <div
      data-slot="grouped-list-row"
      class="relative flex w-full items-stretch px-3 py-3.5 sm:px-4"
    >
      <div
        data-testid="eq-db-axis"
        class={cn(
          'text-muted-foreground flex shrink-0 flex-col items-end justify-between py-7 pr-2.5 text-[0.6875rem] leading-none font-medium tabular-nums select-none',
          eqDisabled && 'opacity-40'
        )}
        aria-hidden="true"
      >
        <span>+{EQUALIZER_MAX_DB} dB</span>
        <span>0 dB</span>
        <span>{EQUALIZER_MIN_DB} dB</span>
      </div>

      <div class="relative min-w-0 flex-1">
        <div
          data-testid="eq-zero-line"
          aria-hidden="true"
          class={cn(
            'bg-separator pointer-events-none absolute top-1/2 right-0 left-0 z-0 h-(--hairline) -translate-y-1/2',
            eqDisabled && 'opacity-40'
          )}
        ></div>

        <div
          class="no-scrollbar relative z-10 flex overflow-x-auto overflow-y-hidden pr-4 sm:grid sm:grid-cols-10 sm:gap-1 sm:overflow-x-visible sm:pr-0 pointer-coarse:flex pointer-coarse:overflow-x-auto pointer-coarse:overflow-y-hidden pointer-coarse:pr-4"
          role="group"
          aria-label="Equalizer frequency bands"
        >
          {#each EQUALIZER_BANDS as band (band.frequency)}
            {@const gain = playbackSettingsStore.equalizerBands[band.index] ?? 0}
            <div
              class="flex w-11 shrink-0 flex-col items-center sm:w-auto sm:min-w-0 pointer-coarse:w-11 pointer-coarse:shrink-0"
            >
              <span
                data-testid="eq-band-value-{band.frequency}"
                class={cn(
                  'flex h-6 items-center justify-center text-[0.6875rem] leading-none font-medium tabular-nums select-none',
                  eqDisabled
                    ? 'text-muted-foreground-dim'
                    : gain !== 0
                      ? 'text-foreground'
                      : 'text-muted-foreground'
                )}
              >
                {formatBandDb(gain)}
              </span>

              <div class="flex h-36 w-full items-center justify-center">
                <input
                  type="range"
                  min={EQUALIZER_MIN_DB}
                  max={EQUALIZER_MAX_DB}
                  step={EQUALIZER_STEP_DB}
                  value={gain}
                  disabled={eqDisabled}
                  aria-label="{band.label} equalizer band"
                  aria-valuetext="{formatBandDb(gain)} dB"
                  oninput={(event) => handleBandInput(band.index, event)}
                  class="accent-primary focus-ring h-32 w-11 cursor-pointer touch-none disabled:cursor-not-allowed disabled:opacity-40 sm:w-8 pointer-coarse:w-11"
                  style="writing-mode: vertical-lr; direction: rtl;"
                />
              </div>

              <span
                class={cn(
                  'flex h-6 items-center justify-center text-[0.6875rem] leading-none font-medium tabular-nums select-none',
                  eqDisabled ? 'text-muted-foreground-dim' : 'text-muted-foreground'
                )}
              >
                {band.shortLabel}
              </span>
            </div>
          {/each}
        </div>

        <div
          aria-hidden="true"
          class="from-card pointer-events-none absolute top-0 right-0 bottom-0 z-20 w-7 bg-linear-to-l to-transparent sm:hidden pointer-coarse:block"
        ></div>
      </div>
    </div>
  </GroupedList.Section>
{/if}

{#if transitionsAvailable()}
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
          bind:this={decreaseCrossfadeBtn}
          type="button"
          aria-label="Decrease crossfade duration"
          disabled={atMinCrossfade}
          onclick={() => handleStepCrossfade(-1)}
          class="focus-ring text-foreground enabled:hover:bg-card relative flex size-8 cursor-pointer items-center justify-center rounded-md transition-colors duration-150 focus-visible:z-10 disabled:cursor-not-allowed disabled:opacity-40 pointer-coarse:size-11"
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
          bind:this={increaseCrossfadeBtn}
          type="button"
          aria-label="Increase crossfade duration"
          disabled={atMaxCrossfade}
          onclick={() => handleStepCrossfade(1)}
          class="focus-ring text-foreground enabled:hover:bg-card relative flex size-8 cursor-pointer items-center justify-center rounded-md transition-colors duration-150 focus-visible:z-10 disabled:cursor-not-allowed disabled:opacity-40 pointer-coarse:size-11"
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
{/if}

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
    <SegmentedControl
      items={MODES}
      value={playbackSettingsStore.mode}
      role="radiogroup"
      labelledBy="normalization-mode-label"
      {disabled}
      onValueChange={(mode) => playbackSettingsStore.setMode(mode)}
      class="w-auto shrink-0"
    />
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
        bind:this={decreasePreampBtn}
        type="button"
        aria-label="Decrease fallback pre-amp"
        disabled={disabled || atMinPreamp}
        onclick={() => handleStepPreamp(-1)}
        class="focus-ring text-foreground enabled:hover:bg-card relative flex size-8 cursor-pointer items-center justify-center rounded-md transition-colors duration-150 focus-visible:z-10 disabled:cursor-not-allowed disabled:opacity-40 pointer-coarse:size-11"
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
        bind:this={increasePreampBtn}
        type="button"
        aria-label="Increase fallback pre-amp"
        disabled={disabled || atMaxPreamp}
        onclick={() => handleStepPreamp(1)}
        class="focus-ring text-foreground enabled:hover:bg-card relative flex size-8 cursor-pointer items-center justify-center rounded-md transition-colors duration-150 focus-visible:z-10 disabled:cursor-not-allowed disabled:opacity-40 pointer-coarse:size-11"
      >
        <Plus class="size-4" aria-hidden="true" />
      </button>
    </div>
  </div>
</GroupedList.Section>
