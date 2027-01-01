<script lang="ts">
  import { onMount } from 'svelte';
  import { toast } from 'svelte-sonner';
  import { Download, FileText, RefreshCw, Search, TrendingUp } from '@lucide/svelte';
  import {
    downloadSupportBundle,
    downloadSystemLogs,
    fetchSystemHealth,
    fetchSystemLogs,
    type HealthCheckStatus,
    type SystemHealthReport,
    type SystemLogsResponse
  } from '#lib/api/system.ts';
  import { Badge, type BadgeVariant } from '#lib/components/ui/badge/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import {
    SegmentedControl,
    tabpanelProps,
    type SegmentedControlItem
  } from '#lib/components/ui/segmented-control/index.ts';
  import { Skeleton } from '#lib/components/ui/skeleton/index.ts';

  type DiagnosticsTab = 'health' | 'logs';
  type LogLevelFilter = 'Trace' | 'Information' | 'Warning' | 'Error';

  type Props = {
    /** Optional initial data (primarily for tests). */
    initialHealth?: SystemHealthReport | null;
    initialLogs?: SystemLogsResponse | null;
    initialTab?: DiagnosticsTab;
  };

  const { initialHealth = null, initialLogs = null, initialTab = 'health' }: Props = $props();

  const TABS: readonly SegmentedControlItem<DiagnosticsTab>[] = [
    { value: 'health', label: 'Health checks' },
    { value: 'logs', label: 'Application logs' }
  ];

  // svelte-ignore state_referenced_locally -- initial prop seeds local UI state.
  let activeTab = $state<DiagnosticsTab>(initialTab);
  // svelte-ignore state_referenced_locally -- initial prop seeds local UI state.
  let health = $state<SystemHealthReport | null>(initialHealth);
  // svelte-ignore state_referenced_locally -- initial prop seeds local UI state.
  let healthLoading = $state(initialHealth === null);
  let healthRefreshing = $state(false);
  let healthError = $state<string | null>(null);

  // svelte-ignore state_referenced_locally -- initial prop seeds local UI state.
  let logs = $state<SystemLogsResponse | null>(initialLogs);
  let logsLoading = $state(false);
  let logsError = $state<string | null>(null);
  let minLevel = $state<LogLevelFilter>('Warning');
  let searchQuery = $state('');

  let downloadingBundle = $state(false);
  let downloadingLogs = $state(false);
  let searchTimer: ReturnType<typeof setTimeout> | null = null;

  async function loadHealth(refresh = false): Promise<void> {
    if (refresh) {
      healthRefreshing = true;
    } else if (!health) {
      healthLoading = true;
    }
    healthError = null;
    try {
      health = await fetchSystemHealth(refresh);
    } catch (err) {
      healthError = err instanceof Error ? err.message : 'Could not load system health.';
    } finally {
      healthLoading = false;
      healthRefreshing = false;
    }
  }

  async function loadLogs(): Promise<void> {
    logsLoading = true;
    logsError = null;
    try {
      logs = await fetchSystemLogs({
        minLevel,
        search: searchQuery,
        limit: 500
      });
    } catch (err) {
      logsError = err instanceof Error ? err.message : 'Could not load application logs.';
    } finally {
      logsLoading = false;
    }
  }

  function handleTabChange(next: DiagnosticsTab): void {
    activeTab = next;
    if (next === 'logs' && logs === null && !logsLoading) {
      void loadLogs();
    }
  }

  function handleLevelChange(event: Event): void {
    const target = event.currentTarget as HTMLSelectElement;
    minLevel = target.value as LogLevelFilter;
    void loadLogs();
  }

  function handleSearchInput(event: Event): void {
    const target = event.currentTarget as HTMLInputElement;
    searchQuery = target.value;
    if (searchTimer) clearTimeout(searchTimer);
    searchTimer = setTimeout(() => {
      void loadLogs();
    }, 200);
  }

  async function handleDownloadBundle(): Promise<void> {
    if (downloadingBundle) return;
    downloadingBundle = true;
    try {
      await downloadSupportBundle();
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Could not download support bundle.');
    } finally {
      downloadingBundle = false;
    }
  }

  async function handleDownloadLogs(): Promise<void> {
    if (downloadingLogs) return;
    downloadingLogs = true;
    try {
      await downloadSystemLogs({ minLevel, search: searchQuery });
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Could not download logs.');
    } finally {
      downloadingLogs = false;
    }
  }

  function statusBadgeVariant(status: HealthCheckStatus): BadgeVariant {
    if (status === 'error') return 'destructive';
    if (status === 'warning') return 'warning';
    return 'secondary';
  }

  function statusDotClass(status: HealthCheckStatus): string {
    if (status === 'error') return 'bg-destructive';
    if (status === 'warning') return 'bg-warning';
    return 'bg-primary';
  }

  function warningBadgeVariant(severity: 'warning' | 'info' | 'error'): BadgeVariant {
    if (severity === 'error') return 'destructive';
    if (severity === 'warning') return 'warning';
    return 'secondary';
  }

  function levelTag(level: string): string {
    switch (level.toLowerCase()) {
      case 'trace':
        return '[TRCE]';
      case 'debug':
        return '[DBG ]';
      case 'information':
        return '[INFO]';
      case 'warning':
        return '[WARN]';
      case 'error':
        return '[ERR ]';
      case 'critical':
        return '[CRIT]';
      default:
        return '[INFO]';
    }
  }

  function levelClass(level: string): string {
    switch (level.toLowerCase()) {
      case 'error':
      case 'critical':
        return 'text-destructive-text';
      case 'warning':
        return 'text-warning-text';
      case 'information':
        return 'text-primary';
      default:
        return 'text-muted-foreground';
    }
  }

  function shortCategory(category: string): string {
    const idx = category.lastIndexOf('.');
    return idx >= 0 && idx + 1 < category.length ? category.slice(idx + 1) : category;
  }

  function formatLogTimestamp(iso: string): string {
    const date = new Date(iso);
    if (Number.isNaN(date.getTime())) return iso;
    return date.toISOString().replace('T', ' ').slice(0, 19);
  }

  function formatCheckedAt(iso: string): string {
    const date = new Date(iso);
    if (Number.isNaN(date.getTime())) return '';
    return date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
  }

  onMount(() => {
    if (initialHealth === null) {
      void loadHealth(false);
    }
    if (activeTab === 'logs' && initialLogs === null) {
      void loadLogs();
    }
    return () => {
      if (searchTimer) clearTimeout(searchTimer);
    };
  });
</script>

<!-- Top controls: view switcher + Re-check + Download support bundle -->
<div class="mx-4 flex flex-wrap items-center justify-between gap-3 md:mx-0">
  <SegmentedControl
    items={TABS}
    bind:value={activeTab}
    onValueChange={handleTabChange}
    role="tablist"
    idPrefix="diagnostics-view"
    label="Diagnostics view"
    class="w-full sm:w-auto sm:min-w-[270px]"
  />

  <div class="flex flex-wrap items-center gap-2">
    <Button
      variant="outline"
      busy={healthRefreshing || logsLoading}
      onclick={() => {
        if (activeTab === 'logs') {
          void loadLogs();
        } else {
          void loadHealth(true);
        }
      }}
    >
      <RefreshCw
        class={['size-4', (healthRefreshing || logsLoading) && 'animate-spin']}
        aria-hidden="true"
      />
      Re-check
    </Button>

    <Button variant="default" busy={downloadingBundle} onclick={() => void handleDownloadBundle()}>
      <Download class="size-4" aria-hidden="true" />
      Download support bundle
    </Button>
  </div>
</div>

<!-- Active panel -->
{#if activeTab === 'health'}
  <div {...tabpanelProps('diagnostics-view', 'health')} class="flex flex-col gap-8">
    {#if healthLoading}
      <GroupedList.Section headingLevel={2} header="System health">
        {#each [1, 2, 3, 4, 5, 6] as idx (idx)}
          <div
            class="border-separator flex min-h-11 items-center justify-between border-b px-4 py-2.5 last:border-b-0"
          >
            <Skeleton class="h-4 w-36" />
            <Skeleton class="h-5 w-20 rounded-full" />
          </div>
        {/each}
      </GroupedList.Section>
    {:else if healthError && !health}
      <GroupedList.Section headingLevel={2} header="System health">
        <div class="p-4">
          <LoadErrorState
            title="Couldn’t load system health"
            detail={healthError}
            grouped={false}
            onRetry={() => void loadHealth(true)}
          />
        </div>
      </GroupedList.Section>
    {:else if health}
      <GroupedList.Section
        headingLevel={2}
        header="System health"
        footer={`Last checked ${formatCheckedAt(health.checkedAtUtc)}${health.cached ? ` (cached for ${health.cacheTtlSeconds}s)` : ''}.`}
      >
        {#each health.checks as check (check.id)}
          <GroupedList.Row label={check.name} sublabel={check.message ?? undefined}>
            {#snippet children()}
              {#if check.remediation}
                <p class="text-footnote text-muted-foreground-dim mt-0.5">{check.remediation}</p>
              {/if}
            {/snippet}
            {#snippet trailing()}
              <div class="flex items-center gap-2.5">
                {#if check.detail}
                  <span class="text-muted-foreground font-mono text-xs">{check.detail}</span>
                {/if}
                <Badge variant={statusBadgeVariant(check.status)} glass={false}>
                  <span
                    class={['size-1.5 rounded-full', statusDotClass(check.status)]}
                    aria-hidden="true"
                  ></span>
                  {check.statusLabel}
                </Badge>
              </div>
            {/snippet}
          </GroupedList.Row>
        {/each}
      </GroupedList.Section>

      {#if health.startupWarnings.length > 0}
        <GroupedList.Section
          headingLevel={2}
          header="Startup warnings"
          footer="Configuration notices detected at startup or in live settings."
        >
          {#each health.startupWarnings as warning (warning.id)}
            <GroupedList.Row label={warning.title} sublabel={warning.message}>
              {#snippet children()}
                {#if warning.remediation}
                  <p class="text-footnote text-muted-foreground-dim mt-0.5">
                    {warning.remediation}
                  </p>
                {/if}
              {/snippet}
              {#snippet trailing()}
                <Badge variant={warningBadgeVariant(warning.severity)} glass={false}>
                  {warning.severity === 'warning'
                    ? 'Warning'
                    : warning.severity === 'error'
                      ? 'Error'
                      : 'Notice'}
                </Badge>
              {/snippet}
            </GroupedList.Row>
          {/each}
        </GroupedList.Section>
      {/if}
    {/if}
  </div>
{:else}
  <div {...tabpanelProps('diagnostics-view', 'logs')} class="flex flex-col gap-8">
    <GroupedList.Section
      headingLevel={2}
      header="Recent application logs"
      footer={
        logs
          ? `Showing ${logs.entries.length} of ${logs.totalMatched} matching entries (${logs.totalBuffered} buffered). Secrets and sign-in links are redacted.`
          : 'Secrets, API keys, cookies, and sign-in links are scrubbed before logs are buffered.'
      }
    >
      <!-- Filter bar -->
      <div
        class="border-separator flex flex-wrap items-center justify-between gap-2.5 border-b px-4 py-3"
      >
        <div class="flex min-w-[220px] flex-1 flex-wrap items-center gap-2">
          <select
            aria-label="Log level"
            value={minLevel}
            onchange={handleLevelChange}
            class="border-control-border bg-background text-foreground focus-ring h-8 rounded-lg border px-2.5 text-xs font-medium"
          >
            <option value="Warning">Warning &amp; Error</option>
            <option value="Trace">All levels</option>
            <option value="Information">Info &amp; above</option>
            <option value="Error">Error only</option>
          </select>

          <div class="relative min-w-[160px] flex-1">
            <Search
              class="text-muted-foreground pointer-events-none absolute top-1/2 left-2.5 size-3.5 -translate-y-1/2"
              aria-hidden="true"
            />
            <input
              type="search"
              value={searchQuery}
              oninput={handleSearchInput}
              placeholder="Filter logs…"
              aria-label="Filter logs"
              class="border-control-border bg-background text-foreground placeholder:text-muted-foreground focus-ring h-8 w-full rounded-lg border pr-3 pl-8 text-xs"
            />
          </div>
        </div>

        <Button
          variant="outline"
          size="sm"
          busy={downloadingLogs}
          onclick={() => void handleDownloadLogs()}
        >
          <FileText class="size-3.5" aria-hidden="true" />
          Download .txt
        </Button>
      </div>

      <!-- Monospace log stream -->
      <div class="bg-surface-sunken max-h-[420px] overflow-auto p-3.5 font-mono text-xs">
        {#if logsLoading && !logs}
          <div class="space-y-2">
            {#each [1, 2, 3, 4, 5] as idx (idx)}
              <Skeleton class="h-4 w-full" />
            {/each}
          </div>
        {:else if logsError}
          <LoadErrorState
            title="Couldn’t load application logs"
            detail={logsError}
            grouped={false}
            onRetry={() => void loadLogs()}
          />
        {:else if !logs || logs.entries.length === 0}
          <p class="text-muted-foreground py-6 text-center font-sans text-sm">
            No log entries match the current filter.
          </p>
        {:else}
          <div class="space-y-1.5">
            {#each logs.entries as entry (entry.id)}
              <div class="flex flex-col gap-0.5">
                <div class="flex gap-2.5 whitespace-nowrap">
                  <span class="text-muted-foreground-dim shrink-0">
                    {formatLogTimestamp(entry.timestampUtc)}
                  </span>
                  <span class={['shrink-0 font-medium', levelClass(entry.level)]}>
                    {levelTag(entry.level)}
                  </span>
                  <span class="text-foreground">
                    {shortCategory(entry.category)}: {entry.message}
                  </span>
                </div>
                {#if entry.exception}
                  <pre class="text-destructive-text pl-6 text-xs whitespace-pre-wrap">{
                    entry.exception
                  }</pre>
                {/if}
              </div>
            {/each}
          </div>
        {/if}
      </div>
    </GroupedList.Section>
  </div>
{/if}

<!-- Tools -->
<GroupedList.Section headingLevel={2} header="Tools">
  <GroupedList.Row
    href="/performance"
    icon={TrendingUp}
    label="Performance"
    sublabel="Pipeline version snapshots and config diffs"
    chevron
  />
</GroupedList.Section>
