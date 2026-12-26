<script lang="ts">
  import { Dialog as DialogPrimitive } from 'bits-ui';
  import { ChevronDown, Loader2, LogOut, X } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import { holdAppInert } from '#lib/actions/inert-app.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { keepOpenForToasts } from '#lib/components/ui/sonner/keep-open.ts';
  import {
    fetchPlaylistCollaborators,
    type LibraryPlaylist,
    type PlaylistCollaboratorAccount,
    type PlaylistCollaboratorRole,
    type PlaylistCollaboratorsResponse
  } from '#lib/api/playlists.ts';
  import { isSubmitEnter } from '#lib/keyboard.ts';
  import { isPlaylistOwner } from '#lib/playlists.ts';
  import { matchesTerms, normalizeFields, searchTerms } from '#lib/search/match.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    open?: boolean;
    playlist: LibraryPlaylist;
    online?: boolean;
    onleft?: () => void;
  };

  let { open = $bindable(false), playlist, online = true, onleft }: Props = $props();

  const owner = $derived(isPlaylistOwner(playlist));

  let loading = $state(false);
  let loadError = $state<string | null>(null);
  let details = $state<PlaylistCollaboratorsResponse | null>(null);

  let inviteQuery = $state('');
  let selectedAccount = $state<PlaylistCollaboratorAccount | null>(null);
  let showSuggestions = $state(false);
  let inviting = $state(false);
  let busyUserId = $state<string | null>(null);
  let leaving = $state(false);

  $effect(() => (open ? holdAppInert() : undefined));

  async function refresh() {
    loading = true;
    loadError = null;
    try {
      details = await fetchPlaylistCollaborators(playlist.id);
    } catch (err) {
      loadError = err instanceof Error ? err.message : 'Could not load collaborators';
    } finally {
      loading = false;
    }
  }

  $effect(() => {
    if (open) {
      inviteQuery = '';
      selectedAccount = null;
      showSuggestions = false;
      void refresh();
    }
  });

  const ownerName = $derived(details?.owner.displayName ?? playlist.ownerDisplayName ?? 'Owner');

  const collaborators = $derived(details?.collaborators ?? playlist.collaborators ?? []);

  const filteredEligible = $derived.by(() => {
    const all = details?.eligibleUsers ?? [];
    const terms = searchTerms(inviteQuery);
    if (terms.length === 0) return all;
    return all.filter((u) => matchesTerms(normalizeFields(u.displayName), terms));
  });

  function initialOf(name: string): string {
    const trimmed = name.trim();
    return trimmed ? trimmed[0].toUpperCase() : '?';
  }

  function pickSuggestion(account: PlaylistCollaboratorAccount) {
    selectedAccount = account;
    inviteQuery = account.displayName;
    showSuggestions = false;
  }

  async function handleInvite() {
    if (!owner || !online || inviting) return;
    const trimmed = inviteQuery.trim();
    if (!trimmed && !selectedAccount) return;

    const exactMatch =
      selectedAccount ??
      (details?.eligibleUsers ?? []).find(
        (u) => u.displayName.toLowerCase() === trimmed.toLowerCase()
      ) ??
      null;

    inviting = true;
    try {
      await playlistsStore.addCollaborator(
        playlist.id,
        exactMatch
          ? { userId: exactMatch.userId, role: 'editor' }
          : { query: trimmed, role: 'editor' }
      );
      toast.success(`Invited ${exactMatch?.displayName ?? trimmed}`);
      inviteQuery = '';
      selectedAccount = null;
      showSuggestions = false;
      await refresh();
    } catch (err) {
      toast.error('Could not invite collaborator', {
        description: err instanceof Error ? err.message : undefined
      });
    } finally {
      inviting = false;
    }
  }

  async function handleRoleChange(userId: string, role: PlaylistCollaboratorRole) {
    if (!owner || !online || busyUserId) return;
    busyUserId = userId;
    try {
      await playlistsStore.updateCollaboratorRole(playlist.id, userId, role);
      await refresh();
    } catch (err) {
      toast.error('Could not update role', {
        description: err instanceof Error ? err.message : undefined
      });
    } finally {
      busyUserId = null;
    }
  }

  async function handleRemove(userId: string, displayName: string) {
    if (!owner || !online || busyUserId) return;
    busyUserId = userId;
    try {
      await playlistsStore.removeCollaborator(playlist.id, userId);
      toast.success(`Removed ${displayName}`);
      await refresh();
    } catch (err) {
      toast.error(`Could not remove ${displayName}`, {
        description: err instanceof Error ? err.message : undefined
      });
    } finally {
      busyUserId = null;
    }
  }

  async function handleLeave() {
    if (owner || !online || leaving) return;
    leaving = true;
    try {
      await playlistsStore.leave(playlist.id);
      toast.success(`Left ${playlist.name}`);
      open = false;
      onleft?.();
    } catch (err) {
      toast.error('Could not leave playlist', {
        description: err instanceof Error ? err.message : undefined
      });
    } finally {
      leaving = false;
    }
  }
</script>

<DialogPrimitive.Root bind:open>
  <DialogPrimitive.Portal>
    <DialogPrimitive.Overlay
      class="data-[state=open]:animate-in data-[state=closed]:animate-out data-[state=closed]:fade-out-0 data-[state=open]:fade-in-0 fixed inset-0 z-50 bg-black/55 backdrop-blur-xs"
    />
    <DialogPrimitive.Content
      onInteractOutside={keepOpenForToasts}
      data-playlist-collaborators-sheet=""
      class={cn(
        'bg-card text-card-foreground border-border fixed inset-x-0 bottom-0 z-50 flex max-h-[85dvh] flex-col rounded-t-2xl border-t shadow-2xl outline-hidden',
        'md:inset-y-0 md:right-0 md:left-auto md:max-h-none md:w-full md:max-w-md md:rounded-none md:border-t-0 md:border-l'
      )}
    >
      <div class="flex items-center justify-between px-6 pt-5 pb-4">
        <DialogPrimitive.Title class="text-lg font-semibold tracking-tight">
          Collaborators
        </DialogPrimitive.Title>
        <DialogPrimitive.Close
          aria-label="Close collaborators"
          class="text-muted-foreground hover:text-foreground focus-visible:ring-ring grid size-8 place-items-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
        >
          <X class="size-4" aria-hidden="true" />
        </DialogPrimitive.Close>
      </div>

      <div class="flex min-h-0 flex-1 flex-col gap-5 overflow-y-auto px-6 pb-6">
        {#if owner}
          <div class="relative flex items-center gap-2.5">
            <div class="relative min-w-0 flex-1">
              <input
                type="text"
                bind:value={inviteQuery}
                disabled={!online || inviting}
                autocomplete="off"
                aria-label="Invite member on this server"
                placeholder="Invite member on this server..."
                onfocus={() => (showSuggestions = true)}
                onblur={() => {
                  setTimeout(() => {
                    showSuggestions = false;
                  }, 150);
                }}
                oninput={() => {
                  selectedAccount = null;
                  showSuggestions = true;
                }}
                onkeydown={(e) => {
                  if (isSubmitEnter(e)) {
                    e.preventDefault();
                    void handleInvite();
                  }
                }}
                class="border-control-border bg-background/60 placeholder:text-muted-foreground focus-visible:border-ring focus-visible:ring-ring h-10 w-full rounded-lg border px-3 text-sm outline-hidden focus-visible:ring-2 disabled:opacity-50"
              />

              {#if showSuggestions && filteredEligible.length > 0}
                <ul
                  role="listbox"
                  aria-label="Eligible server members"
                  class="bg-popover text-popover-foreground border-border absolute inset-x-0 top-full z-20 mt-1.5 max-h-48 overflow-y-auto rounded-lg border p-1 shadow-lg"
                >
                  {#each filteredEligible as account (account.userId)}
                    <li role="option" aria-selected={selectedAccount?.userId === account.userId}>
                      <button
                        type="button"
                        onmousedown={(e) => {
                          e.preventDefault();
                          pickSuggestion(account);
                        }}
                        class="hover:bg-accent hover:text-accent-foreground flex w-full items-center gap-2.5 rounded-md px-2.5 py-2 text-left text-sm transition-colors"
                      >
                        <span
                          aria-hidden="true"
                          class="bg-muted text-foreground grid size-6 shrink-0 place-items-center rounded-full text-xs font-semibold"
                        >
                          {initialOf(account.displayName)}
                        </span>
                        <span class="truncate">{account.displayName}</span>
                      </button>
                    </li>
                  {/each}
                </ul>
              {/if}
            </div>

            <Button
              type="button"
              size="default"
              busy={inviting}
              disabled={!online || !inviteQuery.trim()}
              onclick={() => void handleInvite()}
              class="h-10 shrink-0 rounded-lg px-4 font-semibold"
            >
              {#if inviting}
                <Loader2 class="size-4 animate-spin" aria-hidden="true" />
              {:else}
                Invite
              {/if}
            </Button>
          </div>
        {/if}

        {#if loading && !details && collaborators.length === 0}
          <p
            role="status"
            class="text-muted-foreground flex items-center justify-center gap-2 py-8 text-sm"
          >
            <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Loading collaborators…
          </p>
        {:else if loadError && !details}
          <p class="text-destructive-text py-4 text-sm">{loadError}</p>
        {:else}
          <div
            class="border-border bg-background/40 divide-border divide-y overflow-hidden rounded-xl border"
          >
            <div class="flex items-center justify-between gap-3 px-4 py-3">
              <div class="flex min-w-0 items-center gap-3">
                <span
                  aria-hidden="true"
                  class="bg-primary text-primary-foreground grid size-8 shrink-0 place-items-center rounded-full text-xs font-semibold"
                >
                  {initialOf(ownerName)}
                </span>
                <span class="truncate text-sm font-medium">{ownerName}</span>
              </div>
              <span class="text-muted-foreground shrink-0 text-xs font-medium">Owner</span>
            </div>

            {#each collaborators as collab (collab.userId)}
              <div class="flex items-center justify-between gap-3 px-4 py-3">
                <div class="flex min-w-0 items-center gap-3">
                  <span
                    aria-hidden="true"
                    class="bg-muted text-foreground grid size-8 shrink-0 place-items-center rounded-full text-xs font-semibold"
                  >
                    {initialOf(collab.displayName)}
                  </span>
                  <span class="truncate text-sm font-medium">{collab.displayName}</span>
                </div>

                <div class="flex shrink-0 items-center gap-1.5">
                  {#if owner}
                    <div class="relative inline-flex items-center">
                      <select
                        aria-label="Role for {collab.displayName}"
                        disabled={!online || busyUserId === collab.userId}
                        value={collab.role}
                        onchange={(e) => {
                          const next = e.currentTarget.value as PlaylistCollaboratorRole;
                          void handleRoleChange(collab.userId, next);
                        }}
                        class="bg-secondary text-secondary-foreground hover:bg-accent focus-visible:ring-ring h-7 cursor-pointer appearance-none rounded-full py-0 pr-7 pl-3 text-xs font-medium transition-colors focus-visible:ring-2 focus-visible:outline-hidden disabled:opacity-50"
                      >
                        <option value="editor">Editor</option>
                        <option value="viewer">Viewer</option>
                      </select>
                      <ChevronDown
                        class="text-muted-foreground pointer-events-none absolute right-2 size-3.5"
                        aria-hidden="true"
                      />
                    </div>
                    <Button
                      type="button"
                      variant="ghost"
                      size="icon"
                      busy={busyUserId === collab.userId}
                      disabled={!online}
                      aria-label="Remove {collab.displayName}"
                      title="Remove collaborator"
                      onclick={() => void handleRemove(collab.userId, collab.displayName)}
                      class="text-muted-foreground hover:text-foreground size-7 rounded-full"
                    >
                      {#if busyUserId === collab.userId}
                        <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
                      {:else}
                        <X class="size-3.5" aria-hidden="true" />
                      {/if}
                    </Button>
                  {:else}
                    <span
                      class="bg-secondary text-secondary-foreground inline-flex h-7 items-center rounded-full px-3 text-xs font-medium capitalize"
                    >
                      {collab.role}
                    </span>
                  {/if}
                </div>
              </div>
            {/each}
          </div>

          {#if !owner}
            <Button
              type="button"
              variant="outline"
              busy={leaving}
              disabled={!online}
              onclick={() => void handleLeave()}
              class="text-destructive-text hover:text-destructive-text border-destructive/30 hover:bg-destructive/10 w-full gap-2"
            >
              {#if leaving}
                <Loader2 class="size-4 animate-spin" aria-hidden="true" />
              {:else}
                <LogOut class="size-4" aria-hidden="true" />
              {/if}
              Leave playlist
            </Button>
          {/if}
        {/if}

        <p class="text-muted-foreground mt-auto pt-4 text-xs leading-relaxed">
          Editors can add, remove, and reorder tracks. Viewers can play only.
        </p>
      </div>
    </DialogPrimitive.Content>
  </DialogPrimitive.Portal>
</DialogPrimitive.Root>
