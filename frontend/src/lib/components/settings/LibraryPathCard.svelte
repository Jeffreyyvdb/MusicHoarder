<script lang="ts">
  import { tick, untrack } from 'svelte';
  import { ArrowDown, Check, Folder, Music } from '@lucide/svelte';
  import {
    fetchLibraryPathChanges,
    fetchLibraryPathExample,
    updateSettings,
    type LibraryPathChanges
  } from '#lib/api-client.ts';
  import type { SettingsLibraryOutputView } from '#lib/api/settings.ts';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import FieldRow from '#lib/components/settings/FieldRow.svelte';
  import {
    byFolder,
    insertAt,
    pathPresets,
    PLACEHOLDERS
  } from '#lib/components/settings/library-path.ts';
  import type { SettingsState } from '#lib/components/settings/settings-state.svelte.ts';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Textarea } from '#lib/components/ui/textarea/index.ts';
  import { cn } from '#lib/utils.ts';

  /**
   * How folders and files in the destination are named. Picking or typing only changes the preview:
   * saving moves files that are already in the library, so the changes are shown first.
   */
  type Props = {
    settingsState: SettingsState;
    saved: SettingsLibraryOutputView;
  };
  const { settingsState, saved }: Props = $props();

  const CUSTOM = 'custom';
  const presets = $derived(pathPresets(saved.defaultPathTemplate));
  const presetOf = (template: string) => presets.find((p) => p.template === template)?.id ?? CUSTOM;

  let picked = $state(untrack(() => presetOf(saved.pathTemplate)));
  let template = $state(untrack(() => saved.pathTemplate));
  let example = $state<{ of: string; error: string | null; paths: string[] } | null>(null);
  let changes = $state<LibraryPathChanges | null>(null);
  let reviewing = $state(false);
  let saving = $state(false);
  let error = $state<string | null>(null);
  let justSaved = $state(false);
  let input = $state<HTMLTextAreaElement | null>(null);

  const wanted = $derived(template.trim() || saved.defaultPathTemplate);
  const changed = $derived(wanted !== saved.pathTemplate);
  const folders = $derived(byFolder(example?.paths ?? []));
  const problem = $derived(example?.of === wanted ? example.error : null);

  // The server renders the example, so the preview cannot differ from what a build writes.
  $effect(() => {
    const of = wanted;
    const request = new AbortController();
    const wait = setTimeout(
      async () => {
        try {
          const answer = await fetchLibraryPathExample(of, request.signal);
          if (!request.signal.aborted) example = { of, ...answer };
        } catch {
          if (!request.signal.aborted) {
            example = { of, error: 'Couldn’t load the preview. Try again.', paths: [] };
          }
        }
      },
      untrack(() => example) ? 250 : 0
    );
    return () => {
      clearTimeout(wait);
      request.abort();
    };
  });

  function edited() {
    error = null;
    justSaved = false;
  }

  function pick(id: string) {
    if (saving || reviewing) return;
    picked = id;
    const preset = presets.find((p) => p.id === id);
    if (preset) template = preset.template;
    edited();
  }

  async function insert(text: string) {
    const start = input?.selectionStart ?? template.length;
    const next = insertAt(template, text, start, input?.selectionEnd ?? start);
    template = next.text;
    edited();
    await tick();
    input?.focus();
    input?.setSelectionRange(next.cursor, next.cursor);
  }

  async function review() {
    if (reviewing || saving) return;
    reviewing = true;
    error = null;
    try {
      changes = await fetchLibraryPathChanges(wanted);
    } catch (err) {
      error = err instanceof Error ? err.message : 'Couldn’t check your library files.';
    } finally {
      reviewing = false;
    }
  }

  async function save() {
    if (saving) return;
    const pathTemplate = wanted;
    changes = null;
    saving = true;
    error = null;
    try {
      await settingsState.inOrder(() => updateSettings({ libraryOutput: { pathTemplate } }));
      if (settingsState.settings) {
        settingsState.settings = {
          ...settingsState.settings,
          libraryOutput: { ...saved, pathTemplate }
        };
      }
      justSaved = true;
    } catch (err) {
      error = err instanceof Error ? err.message : 'Couldn’t save the folder and file names.';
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
      <StatusLine tone="success">Saved. The next library build moves your files.</StatusLine>
    {/if}
    <p>
      The track number and year are always in the file’s tags too. When two tracks would get the
      same name, one of them gets its track number or a counter.
    </p>
  </div>
{/snippet}

{#snippet customHint()}
  A <code>/</code> starts a new folder. A part in <code>[ ]</code> is left out when a track has no
  value for it, so <code>{'[{year} - ]'}</code> leaves nothing behind on an album without a year.
{/snippet}

<GroupedList.Section header="Folder and file names" {footer}>
  <div role="radiogroup" aria-label="Folder and file names">
    {#each
      [...presets, { id: CUSTOM, label: 'Custom', example: 'Write your own' }] as option (option.id)
    }
      <GroupedList.Row
        role="radio"
        aria-checked={picked === option.id}
        label={option.label}
        sublabel={option.example}
        onclick={() => pick(option.id)}
      >
        {#snippet trailing()}
          <Check
            class={cn('text-primary size-4 shrink-0', picked !== option.id && 'invisible')}
            aria-hidden="true"
          />
        {/snippet}
      </GroupedList.Row>
    {/each}
  </div>
  {#if picked === CUSTOM}
    <FieldRow label="Template" for="library-path-template" error={problem} hint={customHint}>
      {#snippet control({ describedBy, invalid })}
        <!-- Wraps, so a phone shows all of it. A line break means nothing in a path. -->
        <Textarea
          rows={2}
          bind:ref={input}
          id="library-path-template"
          class="font-mono"
          autocomplete="off"
          autocapitalize="off"
          autocorrect="off"
          spellcheck={false}
          maxlength={300}
          placeholder={saved.defaultPathTemplate}
          aria-describedby={describedBy}
          aria-invalid={invalid}
          disabled={saving || reviewing}
          bind:value={template}
          oninput={() => {
            template = template.replace(/[\r\n]+/g, '');
            edited();
          }}
        />
        <div class="flex flex-wrap gap-1.5 py-1" role="group" aria-label="Insert a placeholder">
          {#each PLACEHOLDERS as placeholder (placeholder.label)}
            <Button
              variant="secondary"
              size="sm"
              disabled={saving || reviewing}
              onclick={() => void insert(placeholder.insert)}
            >
              {placeholder.label}
            </Button>
          {/each}
        </div>
      {/snippet}
    </FieldRow>
  {/if}
  <FieldRow label="Preview" error={picked === CUSTOM ? null : problem}>
    <ul class="text-subheadline flex flex-col gap-2 font-mono md:text-xs">
      {#each folders as { folder, files } (folder)}
        <li class="flex flex-col gap-1">
          <p class="text-muted-foreground flex items-center gap-2">
            <Folder class="size-4 shrink-0" aria-hidden="true" />
            <span class="min-w-0 break-words">{folder}</span>
          </p>
          <ul class="flex flex-col gap-1 pl-6">
            {#each files as file (file)}
              <li class="flex items-center gap-2">
                <Music class="text-muted-foreground size-4 shrink-0" aria-hidden="true" />
                <span class="min-w-0 break-words">{file}</span>
              </li>
            {/each}
          </ul>
        </li>
      {:else}
        <li class="text-muted-foreground">
          {example ? 'Fix the template to see a preview' : 'Loading…'}
        </li>
      {/each}
    </ul>
  </FieldRow>
  {#if changed}
    <ActionRow
      label={saving ? 'Saving…' : reviewing ? 'Checking your library…' : 'Review changes…'}
      onclick={() => void review()}
      disabled={problem !== null}
      busy={saving || reviewing}
    />
  {/if}
</GroupedList.Section>

<AlertDialog.Root
  open={changes !== null}
  onOpenChange={(open) => {
    if (!open) changes = null;
  }}
>
  <AlertDialog.Content class="data-[size=default]:md:max-w-lg">
    {#if changes}
      <AlertDialog.Header>
        <AlertDialog.Title>
          {changes.files === 0
            ? 'Use these names?'
            : changes.files === 1
              ? 'Move 1 file?'
              : `Move ${changes.files.toLocaleString()} files?`}
        </AlertDialog.Title>
        <AlertDialog.Description>
          {#if changes.files === 0}
            No file in your library has to move. New files get these names.
          {:else}
            The next library build moves them. Nothing in the files changes, and no file is
            overwritten. Other apps that read this folder may need to scan it again.
            {#if changes.separated > 0}
              {changes.separated === 1
                ? '1 file shares'
                : `${changes.separated.toLocaleString()} files share`}
              a name with another track and {changes.separated === 1 ? 'gets' : 'get'} a number or
              counter.
            {/if}
          {/if}
        </AlertDialog.Description>
      </AlertDialog.Header>
      {#if changes.examples.length > 0}
        <ul
          class="text-footnote flex max-h-[36svh] min-w-0 flex-col gap-3 overflow-y-auto font-mono md:text-xs"
          aria-label="Examples from your library"
        >
          {#each changes.examples as move (move.from)}
            <li class="flex min-w-0 flex-col gap-0.5">
              <span class="text-muted-foreground break-words">{move.from}</span>
              <span class="flex items-start gap-1.5">
                <ArrowDown class="text-muted-foreground mt-px size-4 shrink-0" aria-hidden="true" />
                <span class="sr-only">becomes</span>
                <span class="min-w-0 break-words">{move.to}</span>
              </span>
            </li>
          {/each}
          {#if changes.files > changes.examples.length}
            <li class="text-muted-foreground font-sans">
              and {(changes.files - changes.examples.length).toLocaleString()} more
            </li>
          {/if}
        </ul>
      {/if}
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <AlertDialog.Action onclick={() => void save()}>
          {changes.files === 0 ? 'Save' : 'Save and move files'}
        </AlertDialog.Action>
      </AlertDialog.Footer>
    {/if}
  </AlertDialog.Content>
</AlertDialog.Root>
