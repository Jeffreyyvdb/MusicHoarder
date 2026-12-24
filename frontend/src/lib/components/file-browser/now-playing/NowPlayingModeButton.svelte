<script lang="ts">
  import type { Component } from 'svelte';
  import type { MediaAvailability } from './media-availability.ts';

  type Props = {
    label: string;
    icon: Component<{ class?: string }>;
    active: boolean;
    /** Media toggles (Lyrics, Video) can stay pressed together and always expose aria-pressed. */
    mediaToggle?: boolean;
    /** Wide two-column layout: non-media tabs use aria-current="true" instead of aria-pressed. */
    wide?: boolean;
    availability?: MediaAvailability;
    /** Reason appended to the accessible name when availability is 'none'. */
    why?: string;
    onclick: () => void;
    /** The control's name in usage analytics, stamped by `scripts/usage/control-names.ts`. */
    'data-ui'?: string;
  };
  const {
    label,
    icon: Icon,
    active,
    mediaToggle = false,
    wide = false,
    availability = 'ready',
    why = '',
    onclick,
    'data-ui': controlName
  }: Props = $props();

  const none = $derived(availability === 'none' && !active);
  const name = $derived(none ? `${label} — ${why}` : label);
</script>

<!-- Lyrics and video can stay pressed together. -->
<!-- oxlint-disable-next-line local/no-dynamic-aria-label-with-pressed -- label stays static while active/available; only appends unavailability reason when aria-disabled -->
<button
  type="button"
  data-ui={controlName}
  class={[
    'focus-visible:ring-ring flex size-11 items-center justify-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
    none
      ? 'text-muted-foreground-dim'
      : active
        ? 'text-foreground'
        : 'text-muted-foreground pointer-fine:hover:text-foreground'
  ]}
  aria-pressed={mediaToggle || !wide ? active : undefined}
  aria-current={!mediaToggle && wide && active ? 'true' : undefined}
  aria-label={name}
  title={name}
  aria-disabled={none || undefined}
  {onclick}
>
  <span
    class={[
      'flex h-8 w-11 items-center justify-center rounded-full transition-colors duration-200',
      active && 'bg-[var(--np-fill)]'
    ]}
  >
    <Icon class="size-[22px]" />
  </span>
</button>
