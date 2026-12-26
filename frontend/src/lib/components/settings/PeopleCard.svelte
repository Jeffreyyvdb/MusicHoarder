<script module lang="ts">
  import type { AlbumSummaryDto, FriendInviteView, FriendView } from '#lib/api-client.ts';

  // The last lists this component loaded. The People list and each person are separate pages (a
  // push remounts it), so a page opens on what was just shown and refreshes behind it instead of
  // flashing a spinner on every push and Back. Minted invite links ride along: they are shown
  // once, and a trip into a person and back must not lose one. The hard reload behind every
  // account switch and sign-out clears it.
  let cache: {
    invites: FriendInviteView[];
    friends: FriendView[];
    mintedUrls: Record<string, string>;
  } | null = null;

  // Owner library albums loaded lazily when a person detail page opens. Cached across person
  // navigations so returning to People and opening another person does not refetch the catalog.
  let catalogCache: AlbumSummaryDto[] | null = null;
</script>

<script lang="ts">
  import { toast } from 'svelte-sonner';
  import { Check, Copy, Ellipsis, Loader2, Mail, RefreshCw, Trash2, X } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Badge } from '#lib/components/ui/badge/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import FieldRow from '#lib/components/settings/FieldRow.svelte';
  import PeopleLibraryPicker from '#lib/components/settings/PeopleLibraryPicker.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import { COPY_FAILED_MESSAGE, copyText } from '#lib/components/settings/copy-text.ts';
  import { validateGrantFields, type GrantScope } from '#lib/components/settings/field-wiring.ts';
  import {
    derivePickerArtists,
    sortPickerAlbums,
    type PickerSelection
  } from '#lib/components/settings/people-library-picker.ts';
  import {
    describeInviteCreatedOutcome,
    describePeopleError,
    validateInviteEmail
  } from '#lib/components/settings/people-invite.ts';
  import {
    activeAlertDialogContainer,
    describeGrantRevokeConfirmation,
    describeInviteRevokeConfirmation,
    executeGrantRevocation,
    executeInviteRevocation,
    formatFriendName,
    formatGrantLabel,
    type PendingGrantRevocation
  } from '#lib/components/settings/people-revocation.ts';
  import { createOptimisticCommitter, sameSet } from '#lib/components/settings/optimistic.ts';
  import { activeMenuContainer, captureListRemovalHandoff } from '#lib/focus-handoff.ts';
  import { personHref } from '#lib/components/settings/sections.ts';
  import { avatar } from '#lib/components/v2/AccountAvatar.svelte';
  import { formatDate } from '#lib/formatters.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import {
    createFriendGrant,
    createFriendInvite,
    fetchAlbums,
    listFriendInvites,
    listFriends,
    eraseFriend,
    removeFriend,
    revokeFriendGrant,
    revokeFriendInvite,
    updatePersonCapabilities,
    type Capability,
    type FriendGrantView
  } from '#lib/api-client.ts';
  import { offersMusicSources } from '#lib/native/ios-limits.ts';

  /**
   * Admin-side management of people: mint/rotate/revoke invite links, and manage what each
   * person can see and do. The invite URL is only ever visible right after minting (the server
   * stores a hash), so "New link" rotates the token — the previous link stops working.
   *
   * Two pages, like Settings › a list › its detail on iOS:
   * - the People list (`personId` null): the invite form, the pending invites, then one row per
   *   person that pushes their page;
   * - one person (`?tab=people&person=<id>`): what they may do (capability switches), what is
   *   shared with them and how to share more, and — last, in red — removing them.
   * It used to be one page with every person's switches and share form inline, about 900px per
   * person on a phone. Secondary row actions sit behind a labelled ••• menu or a 44pt button with
   * a spoken name — never an icon-only button whose label is hidden on a phone.
   */
  type Props = {
    /** The person whose page to show; null shows the People list. */
    personId?: string | null;
    /** Out: the shown person's name, for the nav bar (null on the list, or until loaded). */
    title?: string | null;
  };

  let { personId = null, title = $bindable(null) }: Props = $props();

  let invites = $state<FriendInviteView[]>(cache?.invites ?? []);
  let friends = $state<FriendView[]>(cache?.friends ?? []);
  let isLoading = $state(cache === null);
  let hasLoaded = $state(cache !== null);
  let loadError = $state<string | null>(null);
  let isRetrying = $state(false);

  // Freshly minted links by invite id — the only place a URL can be shown from.
  let mintedUrls = $state<Record<string, string>>(cache?.mintedUrls ?? {});
  let copiedId = $state<string | null>(null);

  let inviteEmail = $state('');
  let inviteError = $state<string | null>(null);
  let sendEmail = $state(false);
  let isCreating = $state(false);

  $effect(() => {
    if (!hasLoaded || isLoading || loadError !== null) return;
    cache = {
      invites: $state.snapshot(invites),
      friends: $state.snapshot(friends),
      mintedUrls: $state.snapshot(mintedUrls)
    };
  });

  let refreshSeq = 0;
  // The person whose details came from the server after they were opened, not from the cache.
  let checkedPersonId = $state<string | null>(null);

  async function refresh(opts?: { retrying?: boolean }) {
    const seq = ++refreshSeq;
    const openPersonId = personId;
    const writesBefore = new Map(capabilityWrites);
    if (opts?.retrying) isRetrying = true;
    try {
      const [i, f] = await Promise.all([listFriendInvites(), listFriends()]);
      if (seq !== refreshSeq) return;
      invites = i;
      // This list may have been read before a permission was changed here: keep that change.
      friends = f.map((p) =>
        capabilityWrites.get(p.id) !== writesBefore.get(p.id) || isSavingCapability(p.id)
          ? { ...p, capabilities: capabilitiesOf(p.id) }
          : p
      );
      hasLoaded = true;
      loadError = null;
      checkedPersonId = openPersonId;
      cache = {
        invites: $state.snapshot(invites),
        friends: $state.snapshot(friends),
        mintedUrls: $state.snapshot(mintedUrls)
      };
    } catch (err) {
      if (seq !== refreshSeq) return;
      const message = describePeopleError(err, 'Could not load people.');
      if (hasLoaded) {
        toast.error(message);
      } else {
        loadError = message;
      }
    } finally {
      if (seq === refreshSeq) {
        isLoading = false;
        isRetrying = false;
      }
    }
  }

  // Again for each person opened: a request to delete an account can be taken back at any time.
  $effect(() => {
    void personId;
    checkedPersonId = null;
    void refresh();
  });

  let wasLoading = false;
  $effect(() => {
    if (isLoading && !wasLoading) {
      liveAnnouncer.announce(personId ? 'Loading person…' : 'Loading people…', {
        politeness: 'polite',
        channel: 'people-loading'
      });
    }
    wasLoading = isLoading;
  });

  function nameOf(friend: FriendView): string {
    return formatFriendName(friend);
  }

  const person = $derived(personId ? (friends.find((f) => f.id === personId) ?? null) : null);

  $effect(() => {
    title = person ? nameOf(person) : null;
  });

  /**
   * Mint an invite link — a new one, or a fresh token for a pending invite ("New link"). Whether
   * it is emailed is always said by the caller: a rotation must not quietly inherit the invite
   * form's switch, which now sits in another section from the menu that rotates.
   */
  async function handleCreateInvite(email: string, opts: { sendEmail: boolean; rotate?: boolean }) {
    isCreating = true;
    if (!opts.rotate) inviteError = null;
    try {
      const created = await createFriendInvite(email, opts.sendEmail || undefined);
      if (created.inviteUrl) mintedUrls = { ...mintedUrls, [created.id]: created.inviteUrl };
      const outcome = describeInviteCreatedOutcome(created, Boolean(opts.rotate));
      if (outcome.tone === 'warning') toast.warning(outcome.message);
      else if (outcome.tone === 'info') toast.info(outcome.message);
      else toast.success(outcome.message);
      if (!opts.rotate) inviteEmail = '';
      await refresh();
    } catch (err) {
      const message = describePeopleError(err, 'Could not create the invite.');
      if (!opts.rotate) inviteError = message;
      toast.error(message);
    } finally {
      isCreating = false;
    }
  }

  function submitInvite() {
    if (isCreating) return;
    const validationError = validateInviteEmail(inviteEmail);
    if (validationError) {
      inviteError = validationError;
      return;
    }
    inviteError = null;
    void handleCreateInvite(inviteEmail.trim(), { sendEmail });
  }

  async function copyLink(inviteId: string) {
    const url = mintedUrls[inviteId];
    if (!url) return;
    if (!(await copyText(url))) {
      toast.error(COPY_FAILED_MESSAGE);
      liveAnnouncer.announce(COPY_FAILED_MESSAGE, {
        politeness: 'assertive',
        channel: 'people-copy'
      });
      return;
    }
    copiedId = inviteId;
    liveAnnouncer.announce('Invite link copied.', {
      politeness: 'polite',
      channel: 'people-copy'
    });
    setTimeout(() => (copiedId = null), 2000);
  }

  let grantsSectionEl = $state<HTMLElement | null>(null);
  let pendingInvitesSectionEl = $state<HTMLElement | null>(null);
  let suppressInviteAutoFocusId: string | null = null;
  let pendingInviteRevoke = $state<FriendInviteView | null>(null);
  let inviteRevokeOpen = $state(false);
  let revokingInviteId = $state<string | null>(null);
  let inviteRestoreFocusId: string | null = null;
  let suppressInviteDialogAutoFocus = false;

  const inviteRevokeCopy = $derived(
    pendingInviteRevoke ? describeInviteRevokeConfirmation(pendingInviteRevoke) : null
  );

  function handleInviteMenuCloseAutoFocus(inviteId: string, e: Event) {
    if (suppressInviteAutoFocusId !== inviteId) return;
    e.preventDefault();
    suppressInviteAutoFocusId = null;
  }

  function requestRevokeInvite(invite: FriendInviteView) {
    if (revokingInviteId === invite.id) return;
    suppressInviteAutoFocusId = invite.id;
    inviteRestoreFocusId = invite.id;
    suppressInviteDialogAutoFocus = false;
    pendingInviteRevoke = invite;
    inviteRevokeOpen = true;
  }

  function handleInviteDialogCloseAutoFocus(e: Event) {
    if (suppressInviteDialogAutoFocus) {
      e.preventDefault();
      suppressInviteDialogAutoFocus = false;
      inviteRestoreFocusId = null;
      return;
    }
    const targetId = inviteRestoreFocusId;
    inviteRestoreFocusId = null;
    if (!targetId) return;
    const trigger = pendingInvitesSectionEl?.querySelector<HTMLElement>(
      `[data-invite-menu="${targetId}"]`
    );
    if (trigger?.isConnected) {
      e.preventDefault();
      trigger.focus({ preventScroll: true });
    }
  }

  async function handleRevokeInvite(invite: FriendInviteView) {
    suppressInviteDialogAutoFocus = true;
    inviteRestoreFocusId = null;
    await executeInviteRevocation(invite, {
      getRevokingId: () => revokingInviteId,
      setRevokingId: (id) => (revokingInviteId = id),
      closeDialog: () => (inviteRevokeOpen = false),
      captureHandoff: (target) => {
        const removedIndex = invites.findIndex((i) => i.id === target.id);
        return captureListRemovalHandoff({
          containers: [
            pendingInvitesSectionEl,
            activeMenuContainer(),
            activeAlertDialogContainer()
          ],
          keys: invites.map((i) => i.id),
          removedIndex,
          resolveItem: (id) =>
            pendingInvitesSectionEl?.querySelector<HTMLElement>(`[data-invite-menu="${id}"]`),
          fallbacks: [() => document.getElementById('invite-email')]
        });
      },
      restoreOnError: (inviteId) => {
        pendingInvitesSectionEl
          ?.querySelector<HTMLElement>(`[data-invite-menu="${inviteId}"]`)
          ?.focus({ preventScroll: true });
      },
      revokeInvite: revokeFriendInvite,
      refresh,
      toast
    });
  }

  // ── grants ─────────────────────────────────────────────────────────────────
  let catalogAlbums = $state<AlbumSummaryDto[]>(catalogCache ?? []);
  let catalogLoaded = $state(catalogCache !== null);
  let catalogLoading = $state(false);
  let catalogError = $state<string | null>(null);

  const sortedCatalogAlbums = $derived(sortPickerAlbums(catalogAlbums));
  const catalogArtists = $derived(derivePickerArtists(catalogAlbums));

  async function loadCatalog() {
    if (catalogLoading) return;
    catalogLoading = true;
    catalogError = null;
    try {
      const loaded = await fetchAlbums();
      catalogAlbums = loaded;
      catalogCache = loaded;
      catalogLoaded = true;
    } catch (err) {
      const message = describePeopleError(err, 'Could not load your library.');
      catalogError = message;
      liveAnnouncer.announce(message, {
        politeness: 'assertive',
        channel: 'people-picker'
      });
    } finally {
      catalogLoading = false;
    }
  }

  $effect(() => {
    if (!personId || catalogLoaded || catalogLoading || catalogError) return;
    void loadCatalog();
  });

  let grantScope = $state<Record<string, GrantScope>>({});
  let grantSelection = $state<Record<string, PickerSelection | null>>({});
  let grantArtistError = $state<Record<string, string | null>>({});
  let grantAlbumError = $state<Record<string, string | null>>({});
  let grantBusy = $state<string | null>(null);

  function scopeOf(friendId: string): GrantScope {
    return grantScope[friendId] ?? 'album';
  }

  function clearGrantErrors(friendId: string) {
    if (grantArtistError[friendId]) grantArtistError = { ...grantArtistError, [friendId]: null };
    if (grantAlbumError[friendId]) grantAlbumError = { ...grantAlbumError, [friendId]: null };
  }

  async function handleAddGrant(friend: FriendView) {
    const scope = scopeOf(friend.id);
    const selected = grantSelection[friend.id] ?? null;
    const artist =
      scope === 'library' ? '' : selected && selected.scope === scope ? selected.artist.trim() : '';
    const album = scope === 'album' && selected?.scope === 'album' ? selected.album.trim() : '';
    const { artistError, albumError } = validateGrantFields(scope, artist, album);
    if (artistError || albumError) {
      grantArtistError = { ...grantArtistError, [friend.id]: artistError };
      grantAlbumError = { ...grantAlbumError, [friend.id]: albumError };
      return;
    }
    clearGrantErrors(friend.id);
    grantBusy = friend.id;
    try {
      await createFriendGrant(friend.id, {
        scope,
        artist: scope === 'library' ? undefined : artist,
        album: scope === 'album' ? album : undefined
      });
      grantSelection = { ...grantSelection, [friend.id]: null };
      toast.success('Shared.');
      liveAnnouncer.announce('Shared.', {
        politeness: 'polite',
        channel: 'people-picker'
      });
      await refresh();
    } catch (err) {
      toast.error(describePeopleError(err, 'Could not share that.'));
    } finally {
      grantBusy = null;
    }
  }

  let pendingGrantRevoke = $state<PendingGrantRevocation | null>(null);
  let grantRevokeOpen = $state(false);
  let revokingGrantId = $state<number | null>(null);
  let grantRestoreFocusId: number | null = null;
  let suppressGrantDialogAutoFocus = false;

  const grantRevokeCopy = $derived(
    pendingGrantRevoke
      ? describeGrantRevokeConfirmation(pendingGrantRevoke.friend, pendingGrantRevoke.grant)
      : null
  );

  function requestRevokeGrant(friend: FriendView, grant: FriendGrantView) {
    if (revokingGrantId === grant.id) return;
    grantRestoreFocusId = grant.id;
    suppressGrantDialogAutoFocus = false;
    pendingGrantRevoke = { friend, grant };
    grantRevokeOpen = true;
  }

  function handleGrantDialogCloseAutoFocus(e: Event) {
    if (suppressGrantDialogAutoFocus) {
      e.preventDefault();
      suppressGrantDialogAutoFocus = false;
      grantRestoreFocusId = null;
      return;
    }
    const targetId = grantRestoreFocusId;
    grantRestoreFocusId = null;
    if (!targetId) return;
    const trigger = grantsSectionEl?.querySelector<HTMLElement>(
      `[data-grant-revoke="${targetId}"]`
    );
    if (trigger?.isConnected) {
      e.preventDefault();
      trigger.focus({ preventScroll: true });
    }
  }

  async function handleRevokeGrant(pending: PendingGrantRevocation) {
    suppressGrantDialogAutoFocus = true;
    grantRestoreFocusId = null;
    await executeGrantRevocation(pending, {
      getRevokingId: () => revokingGrantId,
      setRevokingId: (id) => (revokingGrantId = id),
      closeDialog: () => (grantRevokeOpen = false),
      captureHandoff: (friend, grant) => {
        const removedIndex = friend.grants.findIndex((g) => g.id === grant.id);
        return captureListRemovalHandoff({
          containers: [grantsSectionEl, activeAlertDialogContainer()],
          keys: friend.grants.map((g) => g.id),
          removedIndex,
          resolveItem: (id) =>
            grantsSectionEl?.querySelector<HTMLElement>(`[data-grant-revoke="${id}"]`),
          fallbacks: [() => document.getElementById(`grant-scope-${friend.id}`)]
        });
      },
      restoreOnError: (grantId) => {
        grantsSectionEl
          ?.querySelector<HTMLElement>(`[data-grant-revoke="${grantId}"]`)
          ?.focus({ preventScroll: true });
      },
      revokeGrant: revokeFriendGrant,
      refresh,
      toast
    });
  }

  // Controlled, and closed by the action before its request starts, so the confirm never stays
  // up over the page it has just changed.
  let removeOpen = $state(false);

  async function handleRemoveFriend(friend: FriendView) {
    try {
      await removeFriend(friend.id);
      toast.success(`${friend.email} removed. Their sessions and shares are revoked.`);
      await refresh();
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Could not remove that person.');
    }
  }

  let eraseOpen = $state(false);
  let erasing = $state(false);

  async function handleEraseFriend(friend: FriendView) {
    erasing = true;
    try {
      const { emailSent, alreadyDeleted } = await eraseFriend(
        friend.id,
        !!friend.deletionRequestedAtUtc
      );
      if (emailSent || alreadyDeleted) toast.success(`${friend.email} deleted.`);
      else
        toast.warning(
          `${friend.email} deleted, but no email could be sent. Tell them yourself that it is done.`
        );
    } catch (err) {
      toast.error(describePeopleError(err, 'Could not delete that account.'));
    } finally {
      erasing = false;
    }
    await refresh();
  }

  function grantLabel(grant: FriendGrantView): string {
    return formatGrantLabel(grant);
  }

  // "Sep 22" (with the year only outside this one): short enough that a row's summary stays on
  // one line beside a badge on a phone. The person's own page, with room to spare, uses the full
  // formatDate.
  function shortDate(iso: string): string {
    const date = new Date(iso);
    const thisYear = date.getFullYear() === new Date().getFullYear();
    return date.toLocaleDateString(undefined, {
      month: 'short',
      day: 'numeric',
      year: thisYear ? undefined : 'numeric'
    });
  }

  // A list row's last line: where each person stands, short enough for one line on a phone.
  // Everything else is one tap away, on their page.
  function summaryOf(friend: FriendView): string {
    const parts: string[] = [];
    if (!friend.isDisabled) {
      const n = friend.grants.length;
      if (friend.grants.some((g) => g.scope === 'Library')) parts.push('Entire library');
      else parts.push(n === 0 ? 'Nothing shared' : n === 1 ? '1 share' : `${n} shares`);
    }
    if (friend.lastLoginAtUtc) parts.push(`last seen ${shortDate(friend.lastLoginAtUtc)}`);
    const line = parts.join(' · ');
    return line.charAt(0).toUpperCase() + line.slice(1);
  }

  // ── capabilities ───────────────────────────────────────────────────────────
  /**
   * What each switch means, in the person's terms rather than the enum's. Order is deliberate:
   * the two everyday toggles first, then re-sharing, then the one that hands over the instance.
   */
  const CAPABILITIES: { key: Capability; label: string; hint: string }[] = [
    {
      key: 'TrackListening',
      label: 'Likes and play history',
      hint: 'Keeps their own likes and play counts. Never touches yours.'
    },
    {
      key: 'DownloadMusic',
      label: 'Request downloads',
      hint: 'Requests land in their own library, not yours. No album completion or Spotify subscriptions.'
    },
    {
      key: 'ManageOwnShares',
      label: 'Re-share what they have',
      hint: 'Lets them pass along music you shared with them.'
    },
    {
      key: 'Administer',
      label: 'Administrator',
      hint: 'Full access: invites, capabilities, and the whole pipeline.'
    }
  ];
  const capabilities = CAPABILITIES.filter(
    (c) => c.key !== 'DownloadMusic' || offersMusicSources()
  );

  // Writes in flight, by `${personId}:${capability}`.
  let capabilityBusy = $state<Record<string, boolean>>({});
  // One person's capability writes each send the whole set, so they must land in the order they
  // were made or a slow earlier set could overwrite a later one.
  let capabilityQueue: Promise<unknown> = Promise.resolve();
  // Per person: the switches move at once, and the server's answer is applied only once no later
  // flip for that person is still saving (optimistic.ts).
  const commitCapabilities = createOptimisticCommitter<Capability[]>(sameSet);

  function has(friend: FriendView, capability: Capability): boolean {
    return (friend.capabilities ?? []).includes(capability);
  }

  /** How many permission changes each person has had here, to tell a list read before the last. */
  const capabilityWrites = new Map<string, number>();

  function isSavingCapability(id: string): boolean {
    return Object.entries(capabilityBusy).some(([key, busy]) => busy && key.startsWith(`${id}:`));
  }

  function capabilitiesOf(id: string): Capability[] {
    return friends.find((f) => f.id === id)?.capabilities ?? [];
  }

  async function setCapability(friend: FriendView, capability: Capability, enabled: boolean) {
    // Send the whole desired set, not a delta — matches the endpoint's contract and keeps the
    // request idempotent if it is retried. Built from the current row, which already holds any
    // earlier flip that is still saving.
    const next = new Set<Capability>(capabilitiesOf(friend.id));
    if (enabled) next.add(capability);
    else next.delete(capability);
    const desired = [...next];

    const key = `${friend.id}:${capability}`;
    capabilityBusy = { ...capabilityBusy, [key]: true };
    capabilityWrites.set(friend.id, (capabilityWrites.get(friend.id) ?? 0) + 1);
    const run = capabilityQueue.then(async () => {
      const updated = await updatePersonCapabilities(friend.id, desired);
      // Patched in place (no reload flicker), all but the switches: an answer to an earlier flip
      // lacks any later one still saving, and would turn that switch off under the person's
      // finger. The committer applies the server's set once the last write for them is in.
      friends = friends.map((f) =>
        f.id === updated.id ? { ...f, ...updated, capabilities: f.capabilities } : f
      );
      return updated.capabilities ?? desired;
    });
    capabilityQueue = run.catch(() => {});

    // The switch moves now (and comes back if refused). No success toast: the switch's own
    // position already says it, and flipping several in a row would stack identical toasts.
    const err = await commitCapabilities(friend.id, {
      read: () => capabilitiesOf(friend.id),
      write: (caps) => {
        friends = friends.map((f) => (f.id === friend.id ? { ...f, capabilities: caps } : f));
      },
      next: desired,
      save: () => run
    });
    capabilityBusy = { ...capabilityBusy, [key]: false };
    if (err) {
      toast.error(describePeopleError(err, 'Could not change that.'));
      // The server refused, so re-read rather than trusting the local revert alone.
      await refresh();
    }
  }
</script>

{#snippet badges(friend: FriendView)}
  <span class="flex items-center gap-1.5">
    <!-- Grey like "Removed": a role is a label, and green text is kept for things you can tap. -->
    {#if friend.isAdmin}
      <Badge variant="secondary">Admin</Badge>
    {/if}
    {#if friend.isDisabled}
      <Badge variant="secondary">Removed</Badge>
    {/if}
    {#if friend.deletionRequestedAtUtc}
      <Badge variant="destructive">Delete</Badge>
    {/if}
  </span>
{/snippet}

{#snippet loadingRow(label: string)}
  <GroupedList.Row {label}>
    {#snippet trailing()}
      <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
    {/snippet}
  </GroupedList.Row>
{/snippet}

{#if personId}
  <!-- ── One person ────────────────────────────────────────────────────────── -->
  {#if !person}
    <GroupedList.Section
      footer={hasLoaded ? 'They may have been removed from this server’s list.' : undefined}
    >
      {#if isLoading}
        {@render loadingRow('Loading…')}
      {:else if !hasLoaded && loadError !== null}
        <LoadErrorState
          variant="row"
          grouped={false}
          title="Couldn’t load this person"
          detail={loadError}
          retryLabel="Try again"
          retrying={isRetrying}
          announceChannel="people-load-error"
          onRetry={() => refresh({ retrying: true })}
        />
      {:else if hasLoaded}
        <GroupedList.Row label="This person isn’t on this server" disabled />
      {/if}
    </GroupedList.Section>
  {:else}
    {@const friend = person}
    {@const name = nameOf(friend)}
    <!-- Who they are: the nav bar carries the name, so the cell carries how to reach them. -->
    <GroupedList.Section
      footer={friend.isDisabled
        ? 'Their access was removed: their devices are signed out and nothing is shared with them. A fresh invite brings them back.'
        : undefined}
    >
      <GroupedList.Row
        label={friend.email}
        sublabel={friend.lastLoginAtUtc
          ? `Last seen ${formatDate(friend.lastLoginAtUtc)}`
          : 'Hasn’t signed in yet'}
      >
        {#snippet leading()}
          {@render avatar(name, friend.email, 'size-12 text-headline')}
        {/snippet}
        {#snippet trailing()}
          {@render badges(friend)}
        {/snippet}
      </GroupedList.Row>
    </GroupedList.Section>

    {#if friend.deletionRequestedAtUtc}
      <GroupedList.Section
        footer={checkedPersonId !== friend.id
          ? 'They may have taken this back since. Wait for this page to load, or reload it, before you act on it.'
          : `${friend.isAdmin ? 'They are an administrator, and the server can’t run without one. Make sure another one stays before you delete them. ' : ''}They can take this back until it is done. Delete the account within 30 days of this date, with the button at the bottom of this page; they get an email when it is done. Removing access deletes nothing, and stops them from taking it back.`}
      >
        <GroupedList.Row
          label="Asked for their account to be deleted"
          sublabel="Requested {formatDate(friend.deletionRequestedAtUtc)}"
        />
      </GroupedList.Section>
    {/if}

    {#if !friend.isDisabled}
      <!-- Read from the switch itself rather than friend.isAdmin, so the other three settle the
           moment Administrator is flipped, not when the server answers. -->
      {@const administers = has(friend, 'Administer')}
      <GroupedList.Section
        headingLevel={2}
        header="Permissions"
        footer={administers
          ? 'Administrators have every permission, so the others stay on until you turn Administrator off.'
          : undefined}
      >
        {#each capabilities.filter((c) => c.key !== 'Administer' || friend.canBeAdmin !== false) as capability (capability.key)}
          {@const key = `${friend.id}:${capability.key}`}
          <!-- An administrator holds every other permission by implication: those switches show
               on and are held (the footer says why) instead of offering a flip the server would
               undo. -->
          {@const implied = administers && capability.key !== 'Administer'}
          <SwitchRow
            label={capability.label}
            sublabel={capability.hint}
            checked={implied || has(friend, capability.key)}
            disabled={implied}
            busy={capabilityBusy[key] ?? false}
            onCheckedChange={(checked) => void setCapability(friend, capability.key, checked)}
            ariaLabel={`${capability.label} for ${friend.email}`}
          />
        {/each}
      </GroupedList.Section>

      <!-- What is shared with them, and how to share more. -->
      <GroupedList.Section
        bind:ref={grantsSectionEl}
        headingLevel={2}
        header="Shared with {name}"
        footer="Stopping a share hides it from them on their next refresh."
      >
        {#each friend.grants as grant (grant.id)}
          {@const revokingGrant = revokingGrantId === grant.id}
          <GroupedList.Row label={grantLabel(grant)}>
            {#snippet trailing()}
              <Button
                variant="ghost"
                size="icon"
                data-grant-revoke={grant.id}
                class="text-muted-foreground -my-2 -mr-2 rounded-full pointer-coarse:size-11"
                aria-label={`Stop sharing ${grantLabel(grant)} with ${friend.email}`}
                title="Stop sharing"
                busy={revokingGrant}
                onclick={() => requestRevokeGrant(friend, grant)}
              >
                {#if revokingGrant}
                  <Loader2 class="size-[18px] animate-spin" aria-hidden="true" />
                {:else}
                  <X class="size-[18px]" />
                {/if}
              </Button>
            {/snippet}
          </GroupedList.Row>
        {:else}
          <GroupedList.Row label="Nothing shared yet" disabled />
        {/each}

        <!-- Labels above the fields rather than placeholders, which vanish on the first
             keystroke. Fields are 16px below md so iOS doesn't zoom the page on focus. -->
        <FieldRow label="Share" for="grant-scope-{friend.id}">
          <select
            id="grant-scope-{friend.id}"
            class="bg-input border-control-border focus-visible:border-ring focus-ring h-11 w-full rounded-lg border px-3 text-base md:h-8 md:px-2.5 md:text-sm"
            value={scopeOf(friend.id)}
            onchange={(e) => {
              grantScope = { ...grantScope, [friend.id]: e.currentTarget.value as GrantScope };
              grantSelection = { ...grantSelection, [friend.id]: null };
              clearGrantErrors(friend.id);
            }}
          >
            <option value="album">An album</option>
            <option value="artist">An artist</option>
            <option value="library">The entire library</option>
          </select>
        </FieldRow>
        {@const activeScope = scopeOf(friend.id)}
        {#if activeScope !== 'library'}
          <FieldRow
            label={activeScope === 'album' ? 'Album' : 'Artist'}
            for="grant-picker-{friend.id}"
            error={activeScope === 'album'
              ? grantAlbumError[friend.id]
              : grantArtistError[friend.id]}
          >
            {#snippet control({ describedBy, invalid })}
              <PeopleLibraryPicker
                id="grant-picker-{friend.id}"
                scope={activeScope}
                albums={sortedCatalogAlbums}
                artists={catalogArtists}
                grants={friend.grants}
                loading={catalogLoading}
                loadError={catalogError}
                onRetry={() => void loadCatalog()}
                selected={grantSelection[friend.id] ?? null}
                onSelect={(selection) => {
                  grantSelection = { ...grantSelection, [friend.id]: selection };
                  clearGrantErrors(friend.id);
                }}
                onClear={() => {
                  grantSelection = { ...grantSelection, [friend.id]: null };
                  clearGrantErrors(friend.id);
                }}
                onQueryChange={() => clearGrantErrors(friend.id)}
                {describedBy}
                {invalid}
                busy={grantBusy === friend.id}
              />
            {/snippet}
          </FieldRow>
        {/if}
        <GroupedList.Row onclick={() => handleAddGrant(friend)} busy={grantBusy === friend.id}>
          <span class="text-body text-primary md:text-sm">Share with {name}</span>
          {#snippet trailing()}
            {#if grantBusy === friend.id}
              <Loader2 class="text-muted-foreground size-4 animate-spin" aria-hidden="true" />
            {/if}
          {/snippet}
        </GroupedList.Row>
      </GroupedList.Section>

      <AlertDialog.Root bind:open={grantRevokeOpen}>
        <AlertDialog.Content class="rr-block" onCloseAutoFocus={handleGrantDialogCloseAutoFocus}>
          {#if pendingGrantRevoke && grantRevokeCopy}
            {@const pending = pendingGrantRevoke}
            <AlertDialog.Header>
              <AlertDialog.Title>{grantRevokeCopy.title}</AlertDialog.Title>
              <AlertDialog.Description>{grantRevokeCopy.description}</AlertDialog.Description>
            </AlertDialog.Header>
            <AlertDialog.Footer>
              <AlertDialog.Cancel>{grantRevokeCopy.cancelLabel}</AlertDialog.Cancel>
              <AlertDialog.Action
                variant="destructive"
                onclick={() => {
                  void handleRevokeGrant(pending);
                }}
              >
                {grantRevokeCopy.confirmLabel}
              </AlertDialog.Action>
            </AlertDialog.Footer>
          {/if}
        </AlertDialog.Content>
      </AlertDialog.Root>

      <!-- Last, in its own section, in red. -->
      <GroupedList.Section>
        <AlertDialog.Root bind:open={removeOpen}>
          <AlertDialog.Trigger>
            {#snippet child({ props })}
              <GroupedList.Row {...props} label="Remove access…" destructive />
            {/snippet}
          </AlertDialog.Trigger>
          <AlertDialog.Content class="rr-block">
            <AlertDialog.Header>
              <AlertDialog.Title>Remove {friend.email}?</AlertDialog.Title>
              <AlertDialog.Description>
                Their account is disabled, their devices are signed out and everything you shared is
                revoked. A fresh invite brings them back.
              </AlertDialog.Description>
            </AlertDialog.Header>
            <AlertDialog.Footer>
              <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
              <AlertDialog.Action
                variant="destructive"
                onclick={() => {
                  removeOpen = false;
                  void handleRemoveFriend(friend);
                }}
              >
                Remove access
              </AlertDialog.Action>
            </AlertDialog.Footer>
          </AlertDialog.Content>
        </AlertDialog.Root>
      </GroupedList.Section>
    {/if}

    <GroupedList.Section
      footer="Deletes the account and its personal data for good. Removing access keeps everything."
    >
      <AlertDialog.Root bind:open={eraseOpen}>
        <AlertDialog.Trigger>
          {#snippet child({ props })}
            <GroupedList.Row {...props} label="Delete account…" destructive busy={erasing} />
          {/snippet}
        </AlertDialog.Trigger>
        <AlertDialog.Content class="rr-block">
          <AlertDialog.Header>
            <AlertDialog.Title>Delete {friend.email} for good?</AlertDialog.Title>
            <AlertDialog.Description>
              Their profile, sign-ins, likes, listening history, playlists, requests, shares and the
              chat messages they sent are erased. The music files stay on the server, and so do the
              messages others sent them. You can’t undo this. A new invite to this address starts an
              empty account.
            </AlertDialog.Description>
          </AlertDialog.Header>
          <AlertDialog.Footer>
            <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
            <AlertDialog.Action
              variant="destructive"
              onclick={() => {
                eraseOpen = false;
                void handleEraseFriend(friend);
              }}
            >
              Delete account
            </AlertDialog.Action>
          </AlertDialog.Footer>
        </AlertDialog.Content>
      </AlertDialog.Root>
    </GroupedList.Section>
  {/if}
{:else}
  <!-- ── Invite ─────────────────────────────────────────────────────────────── -->
  <form
    novalidate
    onsubmit={(e) => {
      e.preventDefault();
      submitInvite();
    }}
  >
    <GroupedList.Section
      headingLevel={2}
      header="Invite someone"
      footer="They get their own listen-only account and see nothing until you share albums, artists or your whole library with them. Your music stays yours."
    >
      <FieldRow label="Email" for="invite-email" error={inviteError}>
        {#snippet control({ describedBy, invalid })}
          <Input
            id="invite-email"
            type="email"
            autocomplete="off"
            enterkeyhint="send"
            placeholder="name@example.com"
            bind:value={inviteEmail}
            oninput={() => (inviteError = null)}
            aria-invalid={invalid}
            aria-describedby={describedBy}
            busy={isCreating}
          />
        {/snippet}
      </FieldRow>
      <!-- A switch row, not a 14px checkbox: the whole row is the target. -->
      <SwitchRow
        label="Email the invite link"
        checked={sendEmail}
        disabled={isCreating}
        onCheckedChange={(v) => (sendEmail = v)}
      />
      <GroupedList.Row onclick={submitInvite} busy={isCreating} disabled={!inviteEmail.trim()}>
        <span
          class="text-body md:text-sm {isCreating || !inviteEmail.trim()
            ? 'text-muted-foreground-dim'
            : 'text-primary'}"
        >
          Create invite
        </span>
        {#snippet trailing()}
          {#if isCreating}
            <Loader2 class="text-muted-foreground size-4 animate-spin" aria-hidden="true" />
          {/if}
        {/snippet}
      </GroupedList.Row>
    </GroupedList.Section>
  </form>

  <!-- ── Pending invites ─────────────────────────────────────────────────────── -->
  {#if invites.length > 0}
    <GroupedList.Section
      bind:ref={pendingInvitesSectionEl}
      headingLevel={2}
      header="Pending invites"
    >
      {#each invites as invite (invite.id)}
        {@const revokingInvite = revokingInviteId === invite.id}
        <GroupedList.Row label={invite.email} sublabel="Expires {formatDate(invite.expiresAtUtc)}">
          {#snippet trailing()}
            <DropdownMenu.Root>
              <DropdownMenu.Trigger disabled={revokingInvite}>
                {#snippet child({ props })}
                  <Button
                    {...props}
                    data-invite-menu={invite.id}
                    variant="ghost"
                    size="icon"
                    class="-my-2 -mr-2 pointer-coarse:size-11"
                    aria-label="Actions for the invite to {invite.email}"
                    busy={revokingInvite}
                  >
                    {#if revokingInvite}
                      <Loader2 class="size-5 animate-spin" aria-hidden="true" />
                    {:else}
                      <Ellipsis class="size-5" />
                    {/if}
                  </Button>
                {/snippet}
              </DropdownMenu.Trigger>
              <DropdownMenu.Content
                align="end"
                class="min-w-56"
                onCloseAutoFocus={(e) => handleInviteMenuCloseAutoFocus(invite.id, e)}
              >
                <!-- Two rotations, each saying whether it emails: the invite form's switch is
                     for new invites only. -->
                <DropdownMenu.Item
                  onclick={() =>
                    handleCreateInvite(invite.email, { sendEmail: false, rotate: true })}
                >
                  <RefreshCw />
                  New link
                </DropdownMenu.Item>
                <DropdownMenu.Item
                  onclick={() =>
                    handleCreateInvite(invite.email, { sendEmail: true, rotate: true })}
                >
                  <Mail />
                  Email a new link
                </DropdownMenu.Item>
                <DropdownMenu.Separator />
                <DropdownMenu.Item
                  variant="destructive"
                  onclick={() => requestRevokeInvite(invite)}
                >
                  <Trash2 />
                  Revoke invite
                </DropdownMenu.Item>
              </DropdownMenu.Content>
            </DropdownMenu.Root>
          {/snippet}
        </GroupedList.Row>
        {#if mintedUrls[invite.id]}
          <FieldRow
            label="Invite link"
            hint="Shown once — the server keeps only a fingerprint of this link. New link replaces it."
          >
            <div class="flex items-center gap-1">
              <p class="text-body min-w-0 flex-1 truncate font-mono select-all md:text-xs">
                {mintedUrls[invite.id]}
              </p>
              <Button
                variant="ghost"
                size="icon"
                class="shrink-0 pointer-coarse:size-11"
                aria-label={copiedId === invite.id
                  ? 'Copied'
                  : `Copy the invite link for ${invite.email}`}
                onclick={() => copyLink(invite.id)}
              >
                {#if copiedId === invite.id}
                  <Check class="text-primary size-4" aria-hidden="true" />
                {:else}
                  <Copy class="size-4" aria-hidden="true" />
                {/if}
              </Button>
            </div>
          </FieldRow>
        {/if}
      {/each}
    </GroupedList.Section>
  {/if}

  <AlertDialog.Root bind:open={inviteRevokeOpen}>
    <AlertDialog.Content class="rr-block" onCloseAutoFocus={handleInviteDialogCloseAutoFocus}>
      {#if pendingInviteRevoke && inviteRevokeCopy}
        {@const pending = pendingInviteRevoke}
        <AlertDialog.Header>
          <AlertDialog.Title>{inviteRevokeCopy.title}</AlertDialog.Title>
          <AlertDialog.Description>{inviteRevokeCopy.description}</AlertDialog.Description>
        </AlertDialog.Header>
        <AlertDialog.Footer>
          <AlertDialog.Cancel>{inviteRevokeCopy.cancelLabel}</AlertDialog.Cancel>
          <AlertDialog.Action
            variant="destructive"
            onclick={() => {
              void handleRevokeInvite(pending);
            }}
          >
            {inviteRevokeCopy.confirmLabel}
          </AlertDialog.Action>
        </AlertDialog.Footer>
      {/if}
    </AlertDialog.Content>
  </AlertDialog.Root>

  <!-- ── People ──────────────────────────────────────────────────────────────── -->
  {#if isLoading}
    <GroupedList.Section headingLevel={2} header="People">
      {@render loadingRow('Loading people…')}
    </GroupedList.Section>
  {:else if !hasLoaded && loadError !== null}
    <GroupedList.Section headingLevel={2} header="People">
      <LoadErrorState
        variant="row"
        grouped={false}
        title="Couldn’t load people"
        detail={loadError}
        retryLabel="Try again"
        retrying={isRetrying}
        announceChannel="people-load-error"
        onRetry={() => refresh({ retrying: true })}
      />
    </GroupedList.Section>
  {:else if friends.length === 0}
    <GroupedList.Section
      headingLevel={2}
      header="People"
      footer="Invite someone above; once they accept, they show up here."
    >
      <GroupedList.Row label="No one yet" disabled />
    </GroupedList.Section>
  {:else}
    <GroupedList.Section
      headingLevel={2}
      header="People"
      footer="Open someone to choose what they can do, share music with them, or remove their access."
    >
      {#each friends as friend (friend.id)}
        {@const name = nameOf(friend)}
        <!-- The email under a display name: it is what they sign in with, and the one thing
             that tells two people with the same name apart without opening each. (With no
             display name the email already is the title.) -->
        <GroupedList.Row
          href={personHref(friend.id)}
          label={name}
          sublabel={name !== friend.email ? friend.email : undefined}
          chevron
        >
          <span class="text-subheadline text-muted-foreground md:text-xs">{summaryOf(friend)}</span>
          {#snippet leading()}
            {@render avatar(name, friend.email, 'size-10 text-subheadline')}
          {/snippet}
          {#snippet trailing()}
            {@render badges(friend)}
          {/snippet}
        </GroupedList.Row>
      {/each}
    </GroupedList.Section>
  {/if}
{/if}
