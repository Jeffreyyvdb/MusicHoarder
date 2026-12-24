<script lang="ts">
  import { Check, Users } from '@lucide/svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import { Skeleton, SkeletonRegion } from '#lib/components/ui/skeleton/index.ts';
  import type { ChatPerson } from '#lib/api-client.ts';
  import { chatStore } from '#lib/stores/chat.svelte.ts';
  import { peoplePickerStatusAnnouncement } from '#lib/announcements.ts';
  import { filterRowsBySearch, type SearchEntry } from '#lib/search/match.ts';
  import { cn } from '#lib/utils.ts';
  import ChatAvatar from './ChatAvatar.svelte';

  // Who to send something to: the people you can reach, those you talk to most recently first,
  // each a row with a check (several at once) or a plain tap (one, for "New message").
  type Props = {
    people: ChatPerson[];
    loading?: boolean;
    error?: string | null;
    retrying?: boolean;
    onretry?: () => void;
    /** Ids picked so far (multiple mode). */
    selected?: string[];
    multiple?: boolean;
    onpick: (person: ChatPerson) => void;
  };
  const {
    people,
    loading = false,
    error = null,
    retrying = false,
    onretry,
    selected = [],
    multiple = false,
    onpick
  }: Props = $props();

  let query = $state('');
  let liveStatus = $state('');
  let hasFiltered = false;

  const peopleSearchCache = new WeakMap<ChatPerson, SearchEntry<ChatPerson>>();
  const ordered = $derived.by(() => {
    const recency = new Map<string, number>();
    chatStore.conversations.forEach((c, index) => {
      for (const m of c.members) if (!recency.has(m.id)) recency.set(m.id, index);
    });
    return [...filterRowsBySearch(people, query, (p) => [p.name, p.email], peopleSearchCache)].sort(
      (a, b) =>
        (recency.get(a.id) ?? Number.MAX_SAFE_INTEGER) -
          (recency.get(b.id) ?? Number.MAX_SAFE_INTEGER) || a.name.localeCompare(b.name)
    );
  });

  // Settle rapid keystrokes into a single polite count update, and announce immediately when
  // the query clears so screen readers report restored results without moving focus.
  $effect(() => {
    const trimmed = query.trim();
    const shown = ordered.length;
    const total = people.length;

    if (!trimmed) {
      if (!hasFiltered) return;
      hasFiltered = false;
      liveStatus = peoplePickerStatusAnnouncement('', shown, total);
      return;
    }

    hasFiltered = true;
    const next = peoplePickerStatusAnnouncement(trimmed, shown, total);
    const timer = setTimeout(() => {
      liveStatus = next;
    }, 250);
    return () => clearTimeout(timer);
  });
</script>

<!-- rr-block: names and email addresses, never in a session recording (Analytics.svelte). -->
<div class="rr-block flex flex-col gap-4">
  {#if people.length > 6}
    <SearchField bind:value={query} label="Search people" class="mx-4 md:mx-0" />
  {/if}

  {#if error || retrying}
    <LoadErrorState
      variant="row"
      title="Couldn't load people"
      detail="MusicHoarder couldn't reach the server. Try again in a moment."
      {retrying}
      onRetry={() => onretry?.()}
    />
  {:else if loading}
    <SkeletonRegion label="Loading people…" announceChannel="people-picker-loading">
      <GroupedList.Section>
        {#each Array(3) as _, i (i)}
          <div class="flex items-center gap-3 px-4 py-2.5">
            <Skeleton class="size-10 shrink-0 rounded-full" />
            <Skeleton class="h-4 w-1/2" />
          </div>
        {/each}
      </GroupedList.Section>
    </SkeletonRegion>
  {:else if people.length === 0}
    <EmptyState
      icon={Users}
      title="Nobody to send to yet"
      hint="You can chat with the administrators of this MusicHoarder and the people you share music with."
    />
  {:else if ordered.length === 0}
    <EmptyState
      role={null}
      icon={Users}
      title="No one by that name"
      action={{ label: 'Clear search', onclick: () => (query = '') }}
    />
  {:else}
    <GroupedList.Section>
      {#each ordered as person (person.id)}
        {@const picked = selected.includes(person.id)}
        <GroupedList.Row
          label={person.name}
          sublabel={person.email ?? (person.isAdmin ? 'Administrator' : undefined)}
          onclick={() => onpick(person)}
          aria-pressed={multiple ? picked : undefined}
        >
          {#snippet leading()}
            <ChatAvatar {person} size={40} />
          {/snippet}
          {#snippet trailing()}
            {#if multiple}
              <span
                aria-hidden="true"
                class={cn(
                  'grid size-6 place-items-center rounded-full border-2',
                  picked
                    ? 'bg-primary border-primary text-primary-foreground'
                    : 'border-muted-foreground-dim'
                )}
              >
                {#if picked}<Check class="size-4" strokeWidth={3} />{/if}
              </span>
            {/if}
          {/snippet}
        </GroupedList.Row>
      {/each}
    </GroupedList.Section>
  {/if}

  <!-- Keep the status region mounted before typing so assistive technologies announce match counts reliably. -->
  <span class="sr-only" role="status" aria-live="polite" aria-atomic="true">{liveStatus}</span>
</div>
