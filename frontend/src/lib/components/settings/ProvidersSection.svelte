<script lang="ts">
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import ProviderModulesPanel from '#lib/components/settings/ProviderModulesPanel.svelte';
  import SettingsFailedBanner from '#lib/components/settings/SettingsFailedBanner.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import type { SettingsState } from '#lib/components/settings/settings-state.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { updateSettings } from '#lib/api-client.ts';

  type Props = {
    admin: boolean;
    demo: boolean;
    settingsState: SettingsState;
  };

  const { admin, demo, settingsState }: Props = $props();

  $effect(() => {
    if (!admin) return;
    void settingsState.ensureProviderModules(admin);
    void settingsState.ensureSettings(admin);
  });

  let autoSyncSaving = $state(0);
  let autoSyncError = $state<string | null>(null);

  async function toggleAutoSync(value: boolean) {
    if (!settingsState.settings) return;
    autoSyncError = null;
    autoSyncSaving += 1;
    const err = await settingsState.commitSetting('lyricsAutoSync', {
      read: () => settingsState.settings?.lyricsTranscription.autoSync ?? false,
      write: (v) => {
        if (settingsState.settings) {
          settingsState.settings = {
            ...settingsState.settings,
            lyricsTranscription: {
              ...settingsState.settings.lyricsTranscription,
              autoSync: v,
              autoSyncChosen: true
            }
          };
        }
      },
      next: value,
      save: async () => {
        await settingsState.inOrder(() =>
          updateSettings({ lyricsTranscription: { autoSync: value } })
        );
      }
    });
    if (err) {
      autoSyncError = err instanceof Error ? err.message : 'Failed to save the AI lyrics setting.';
    }
    autoSyncSaving -= 1;
  }
</script>

<SettingsFailedBanner
  failed={settingsState.settingsFailed}
  retrying={settingsState.settingsLoading}
  onRetry={() => void settingsState.retrySettings(admin)}
/>

<ProviderModulesPanel
  categories={settingsState.providerCategories}
  loading={settingsState.providersLoading && !settingsState.providerCategories}
  failed={settingsState.providersFailed}
  {admin}
  {demo}
  onRetry={() => void settingsState.retryProviderModules(admin)}
  onCategoriesChange={(next) => {
    settingsState.providerCategories = next;
  }}
  onModuleUpdated={settingsState.syncSettingsForModule}
  onCategoryReset={(updated) => {
    for (const mod of updated.providers) settingsState.syncSettingsForModule(mod);
  }}
  onAnnounce={(message) => {
    liveAnnouncer.announce(message, { politeness: 'polite', channel: 'settings-status' });
  }}
/>

<!-- An API too old to report the choice would ignore the switch, so it is not offered there. -->
{#if admin && settingsState.settings?.lyricsTranscription.enabled && settingsState.settings.lyricsTranscription.autoSyncChosen !== undefined}
  {#snippet autoSyncFooter()}
    <div class="flex flex-col gap-2">
      {#if autoSyncError}
        <StatusLine tone="error">{autoSyncError}</StatusLine>
      {/if}
      <p>
        Songs without synced lyrics are sent, whole, to the transcription provider: their official
        words get timed to the music, and songs with none get the words the AI hears. It works from
        the newest and oldest songs inward and leaves part of the provider's hourly and daily
        allowance for the AI lyrics button. A provider that bills per minute charges for every song.
      </p>
    </div>
  {/snippet}

  <GroupedList.Section
    header="Background lyrics automation"
    headingLevel={2}
    footer={autoSyncFooter}
  >
    <SwitchRow
      label="AI-timed lyrics in the background"
      sublabel="Gives every song without synced lyrics AI-timed ones, a few at a time."
      checked={settingsState.settings.lyricsTranscription.autoSync ?? false}
      busy={autoSyncSaving > 0}
      onCheckedChange={(v) => void toggleAutoSync(v)}
    />
  </GroupedList.Section>
{/if}
