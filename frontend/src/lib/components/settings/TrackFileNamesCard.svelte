<script lang="ts">
  import { untrack } from 'svelte';
  import { Check, Folder, Music } from '@lucide/svelte';
  import { updateSettings } from '#lib/api-client.ts';
  import type { SettingsLibraryOutputView, TrackFileNameFormat } from '#lib/api/settings.ts';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import FieldRow from '#lib/components/settings/FieldRow.svelte';
  import type { SettingsState } from '#lib/components/settings/settings-state.svelte.ts';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { cn } from '#lib/utils.ts';

  /**
   * How track files are named. Picking a format only changes the preview: saving it renames every
   * file in the library, so that takes a second, explicit tap.
   */
  type Props = {
    settingsState: SettingsState;
    saved: SettingsLibraryOutputView;
  };
  const { settingsState, saved }: Props = $props();

  // One made-up album, in the order a file browser lists it. Two of its tracks share a title, to
  // show that one of them keeps its number.
  const FORMATS: readonly {
    value: TrackFileNameFormat;
    label: string;
    example: string;
    files: readonly string[];
  }[] = [
    {
      value: 'Numbered',
      label: 'Track number and title',
      example: '01 - Title.flac',
      files: [
        '01 - Night Drive.flac',
        '02 - Interlude.flac',
        '03 - Daylight.flac',
        '04 - Interlude.flac'
      ]
    },
    {
      value: 'TitleOnly',
      label: 'Title only',
      example: 'Title.flac',
      files: ['04 - Interlude.flac', 'Daylight.flac', 'Interlude.flac', 'Night Drive.flac']
    }
  ];

  let picked = $state(untrack(() => saved.trackFileNameFormat));
  let saving = $state(false);
  let error = $state<string | null>(null);
  let justSaved = $state(false);

  const preview = $derived(FORMATS.find((f) => f.value === picked) ?? FORMATS[0]);
  const changed = $derived(picked !== saved.trackFileNameFormat);

  function pick(format: TrackFileNameFormat) {
    if (saving) return;
    picked = format;
    error = null;
    justSaved = false;
  }

  async function save() {
    if (saving) return;
    const trackFileNameFormat = picked;
    saving = true;
    error = null;
    try {
      await settingsState.inOrder(() => updateSettings({ libraryOutput: { trackFileNameFormat } }));
      if (settingsState.settings) {
        settingsState.settings = {
          ...settingsState.settings,
          libraryOutput: { trackFileNameFormat }
        };
      }
      justSaved = true;
    } catch (err) {
      error = err instanceof Error ? err.message : 'Couldn’t save the file name format.';
    } finally {
      saving = false;
    }
  }
</script>

{#snippet footer()}
  <div class="flex flex-col gap-2">
    {#if error}
      <StatusLine tone="error">{error}</StatusLine>
    {:else if justSaved}
      <StatusLine tone="success">
        Saved. The next library build renames your files, which can take a while.
      </StatusLine>
    {/if}
    <p>
      Folders stay the same, and the track number is always in the file’s tags.
      {#if picked === 'TitleOnly'}
        When two tracks in a folder share a title, one of them keeps its number.
      {/if}
    </p>
    {#if changed}
      <p>
        This also renames the files already in your library. Other apps that read this folder may
        need to scan it again.
      </p>
    {/if}
  </div>
{/snippet}

<GroupedList.Section header="Track file names" {footer}>
  <div role="radiogroup" aria-label="Track file names">
    {#each FORMATS as format (format.value)}
      <GroupedList.Row
        role="radio"
        aria-checked={picked === format.value}
        label={format.label}
        sublabel={format.example}
        onclick={() => pick(format.value)}
      >
        {#snippet trailing()}
          <Check
            class={cn('text-primary size-4 shrink-0', picked !== format.value && 'invisible')}
            aria-hidden="true"
          />
        {/snippet}
      </GroupedList.Row>
    {/each}
  </div>
  <FieldRow label="Preview">
    <div class="text-subheadline flex flex-col gap-1 font-mono md:text-xs">
      <p class="text-muted-foreground flex items-center gap-2">
        <Folder class="size-4 shrink-0" aria-hidden="true" />
        <span class="min-w-0 break-words">Artist/2024 - Album</span>
      </p>
      <ul class="flex flex-col gap-1 pl-6">
        {#each preview.files as file (file)}
          <li class="flex items-center gap-2">
            <Music class="text-muted-foreground size-4 shrink-0" aria-hidden="true" />
            <span class="min-w-0 break-words">{file}</span>
          </li>
        {/each}
      </ul>
    </div>
  </FieldRow>
  {#if changed}
    <ActionRow
      label={saving ? 'Saving…' : 'Save and rename files'}
      onclick={() => void save()}
      busy={saving}
    />
  {/if}
</GroupedList.Section>
