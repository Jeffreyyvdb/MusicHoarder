<script lang="ts">
  import releases from '../../../../release-notes/data.mjs';
  import type { NoteKind, Release, ReleaseNote } from '../../../../release-notes/build.mjs';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { formatReleaseDate } from '#lib/formatters.ts';
  import { ChevronRight, ExternalLink } from '@lucide/svelte';

  const REPO_URL = 'https://github.com/Jeffreyyvdb/MusicHoarder';

  const KINDS: readonly { kind: NoteKind; title: string; one: string; many: string }[] = [
    { kind: 'feature', title: 'New features', one: 'new feature', many: 'new features' },
    { kind: 'performance', title: 'Performance', one: 'speed-up', many: 'speed-ups' },
    { kind: 'fix', title: 'Bug fixes', one: 'fix', many: 'fixes' }
  ];

  const AREA_NAMES: Readonly<Record<string, string>> = { a11y: 'Accessibility', ios: 'iOS' };

  const uid = $props.id();
  // The newest entry starts open; the rest are one row each, since a week can hold 200 changes.
  let open = $state<Record<number, boolean>>({ 0: true });

  const titleOf = (release: Release) =>
    release.version ? `Version ${release.version}` : 'Since the last release';

  function summaryOf(release: Release): string {
    const counts = KINDS.flatMap(({ kind, one, many }) => {
      const count = release.notes.filter((note) => note.kind === kind).length;
      return count ? `${count} ${count === 1 ? one : many}` : [];
    });
    return [`Up to ${formatReleaseDate(release.notes[0]?.date)}`, ...counts].join(' · ');
  }

  function detailOf(note: ReleaseNote): string {
    const date = formatReleaseDate(note.date);
    if (!note.area) return date;
    const words = note.area.replaceAll('-', ' ');
    return `${AREA_NAMES[note.area] ?? words[0].toUpperCase() + words.slice(1)} · ${date}`;
  }
</script>

{#snippet externalLinkIcon()}
  <ExternalLink class="text-muted-foreground size-4 shrink-0" aria-hidden="true" />
{/snippet}

{#each releases as release, i (release.version)}
  {@const panelId = `${uid}-${i}`}
  <GroupedList.Section>
    <GroupedList.Row
      label={titleOf(release)}
      sublabel={summaryOf(release)}
      onclick={() => (open[i] = !open[i])}
      disclosure={{ open: open[i] ?? false, controls: panelId }}
    >
      {#snippet leading()}
        <ChevronRight
          class="text-muted-foreground size-5 shrink-0 transition-transform duration-200 ease-[cubic-bezier(0.23,1,0.32,1)] {open[
            i
          ]
            ? 'rotate-90'
            : ''}"
          aria-hidden="true"
        />
      {/snippet}
    </GroupedList.Row>
    {#if open[i]}
      <div id={panelId}>
        {#each KINDS as { kind, title } (kind)}
          {@const notes = release.notes.filter((note) => note.kind === kind)}
          {#if notes.length > 0}
            <h2 class="text-footnote text-muted-foreground px-4 pt-4 pb-1 font-semibold">
              {title}
            </h2>
            {#each notes as note, n (n)}
              <GroupedList.Row
                label={note.text}
                sublabel={detailOf(note)}
                href={note.pr ? `${REPO_URL}/pull/${note.pr}` : undefined}
                target={note.pr ? '_blank' : undefined}
                rel={note.pr ? 'noopener noreferrer' : undefined}
                trailing={note.pr ? externalLinkIcon : undefined}
              />
            {/each}
          {/if}
        {/each}
      </div>
    {/if}
  </GroupedList.Section>
{/each}

<GroupedList.Section
  footer={
    releases.length === 0
      ? 'This build was made without its history, so its changes can’t be listed here.'
      : undefined
  }
>
  <GroupedList.Row
    href="{REPO_URL}/releases"
    target="_blank"
    rel="noopener noreferrer"
    label={releases.length === 0 ? 'Release notes on GitHub' : 'Older releases on GitHub'}
    trailing={externalLinkIcon}
  />
</GroupedList.Section>
