<script lang="ts">
  import type { Component } from 'svelte';
  import { page } from '$app/state';
  import { ChevronRight, Settings, TriangleAlert } from '@lucide/svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { cn } from '#lib/utils.ts';

  /**
   * Shared setup notice for unconfigured features. Built on GroupedList.Section and GroupedList.Row
   * so it fits natively into grouped pages: a plain-language warning row, an optional server-flag
   * note, an optional admin-only collapsible technical details disclosure, and an admin-only
   * disclosure row linking directly to the target Settings section/group.
   * Non-admin and demo accounts never receive links to admin-only Settings tabs or raw config keys.
   */
  type Props = {
    title: string;
    description: string;
    /** Optional copy shown to non-admin / demo users instead of admin setup instructions. */
    nonAdminDescription?: string;
    /** Optional plain-language note for server-only settings that cannot be changed in Settings. */
    serverNote?: string;
    /** Optional raw server config key/instructions hidden behind an admin-only disclosure row. */
    technicalDetails?: string;
    /** Target Settings URL (e.g. `instanceGroupHref('ai-grading')` or `sectionHref('sources')`). */
    settingsHref?: string | null;
    /** Primary label for the admin-only Settings disclosure row. */
    actionLabel?: string;
    /** Secondary trailing destination label (e.g. "Keys and integrations · AI grading"). */
    settingsLocation?: string;
    /** Optional footer footnote rendered under the grouped section. */
    footer?: string;
    /** Leading icon for the notice row (defaults to amber warning triangle). */
    icon?: Component<{ class?: string; strokeWidth?: number }>;
    /** Leading icon tile styling (defaults to amber warning tint). */
    iconClass?: string;
    /** Optional outer class passed to GroupedList.Section. */
    class?: string;
    /** Optional card container class passed to GroupedList.Section. */
    contentClass?: string;
  };

  const {
    title,
    description,
    nonAdminDescription,
    serverNote,
    technicalDetails,
    settingsHref = null,
    actionLabel = 'Configure in Settings',
    settingsLocation,
    footer,
    icon = TriangleAlert,
    iconClass = 'bg-warning/15 text-warning-text',
    class: className,
    contentClass
  }: Props = $props();

  const admin = $derived(isAdmin(page.data.user));
  const bodyCopy = $derived(admin ? description : (nonAdminDescription ?? description));
  let technicalOpen = $state(false);
  const technicalDetailsId = $props.id();
</script>

<GroupedList.Section {footer} class={className} {contentClass}>
  <GroupedList.Row {icon} {iconClass} label={title} sublabel={bodyCopy}>
    {#if serverNote}
      <span class="text-footnote text-muted-foreground mt-1 block md:text-xs">{serverNote}</span>
    {/if}
  </GroupedList.Row>
  {#if admin && technicalDetails}
    <GroupedList.Row
      onclick={() => (technicalOpen = !technicalOpen)}
      disclosure={{ open: technicalOpen, controls: technicalDetailsId }}
      label="Technical details"
    >
      {#snippet trailing()}
        <ChevronRight
          class={cn(
            'text-muted-foreground-dim size-4 transition-transform duration-200',
            technicalOpen && 'rotate-90'
          )}
          strokeWidth={2.5}
          aria-hidden="true"
        />
      {/snippet}
    </GroupedList.Row>
    {#if technicalOpen}
      <GroupedList.Row id={technicalDetailsId}>
        <span class="text-footnote text-muted-foreground font-mono break-words md:text-xs">
          {technicalDetails}
        </span>
      </GroupedList.Row>
    {/if}
  {/if}
  {#if admin && settingsHref}
    <GroupedList.Row href={settingsHref} value={settingsLocation} chevron>
      <span class="text-body text-primary flex items-center gap-2 font-medium md:text-sm">
        <Settings class="size-4 shrink-0" aria-hidden="true" />
        <span>{actionLabel}</span>
      </span>
    </GroupedList.Row>
  {/if}
</GroupedList.Section>
