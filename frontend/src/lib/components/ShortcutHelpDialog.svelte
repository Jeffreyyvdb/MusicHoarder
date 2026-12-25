<script lang="ts">
  import * as Dialog from '#lib/components/ui/dialog/index.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import { isApplePlatform } from '#lib/keyboard.ts';
  import { shortcutPrefs } from '#lib/stores/shortcut-prefs.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    open?: boolean;
  };

  let { open = $bindable(false) }: Props = $props();

  const apple = $derived(isApplePlatform());
  const mod = $derived(apple ? '⌘' : 'Ctrl+');
  const shift = $derived(apple ? '⇧' : 'Shift+');

  type ShortcutKey = {
    text: string;
    singleKey?: boolean;
  };

  type ShortcutRow = {
    label: string;
    keys: readonly ShortcutKey[];
    singleKey?: boolean;
  };

  type ShortcutGroup = {
    heading: string;
    items: readonly ShortcutRow[];
  };

  const groups = $derived<readonly ShortcutGroup[]>([
    {
      heading: 'Playback',
      items: [
        { label: 'Play / Pause', keys: [{ text: 'Space' }] },
        { label: 'Next track', keys: [{ text: 'N' }], singleKey: true },
        { label: 'Previous track', keys: [{ text: 'P' }], singleKey: true },
        { label: 'Seek backward 10s', keys: [{ text: 'J' }], singleKey: true },
        { label: 'Seek forward 10s', keys: [{ text: 'L' }], singleKey: true },
        { label: 'Volume up 5%', keys: [{ text: `${shift}↑` }] },
        { label: 'Volume down 5%', keys: [{ text: `${shift}↓` }] },
        { label: 'Mute / Unmute', keys: [{ text: 'M' }], singleKey: true },
        { label: 'Toggle shuffle', keys: [{ text: `${shift}S` }], singleKey: true },
        { label: 'Cycle repeat', keys: [{ text: 'R' }], singleKey: true }
      ]
    },
    {
      heading: 'Navigation',
      items: [
        {
          label: 'Search / Command palette',
          keys: [{ text: `${mod}K` }, { text: '/', singleKey: true }]
        },
        { label: 'Song details', keys: [{ text: `${mod}I` }] },
        { label: 'Toggle sidebar', keys: [{ text: `${mod}B` }] },
        {
          label: 'Keyboard shortcuts',
          keys: [{ text: '?', singleKey: true }, { text: `${mod}/` }]
        }
      ]
    },
    {
      heading: 'View-scoped',
      items: [
        {
          label: 'Inbox: Accept / Skip / Reject',
          keys: [{ text: `${shift}A` }, { text: 'S' }, { text: `${shift}R` }],
          singleKey: true
        },
        { label: 'Inbox: Navigate queue', keys: [{ text: '←' }, { text: '→' }] },
        {
          label: 'Video: Play / Fullscreen / PiP / Mute',
          keys: [{ text: 'K' }, { text: 'F' }, { text: 'I' }, { text: 'M' }],
          singleKey: true
        },
        { label: 'Album: Hide missing tracks', keys: [{ text: 'H' }], singleKey: true }
      ]
    }
  ]);
</script>

<Dialog.Root bind:open>
  <Dialog.Content
    overlayClass="z-75"
    class="z-75 flex max-h-[85svh] flex-col gap-0 overflow-hidden p-0 md:max-w-lg"
  >
    <Dialog.Header class="border-separator shrink-0 border-b px-5 pt-4 pr-11 pb-3">
      <Dialog.Title>Keyboard shortcuts</Dialog.Title>
      <Dialog.Description>
        Control playback and navigate MusicHoarder from anywhere.
      </Dialog.Description>
    </Dialog.Header>

    <div class="min-h-0 flex-1 space-y-4 overflow-y-auto overscroll-contain px-5 py-3.5">
      {#each groups as group (group.heading)}
        <section class="space-y-1">
          <h3 class="text-muted-foreground text-xs font-medium tracking-wide uppercase">
            {group.heading}
          </h3>
          <dl class="divide-separator divide-y">
            {#each group.items as item (item.label)}
              <div
                class={cn(
                  'flex items-center justify-between gap-3 py-1.5 text-sm',
                  item.singleKey &&
                    !shortcutPrefs.enabled &&
                    'text-muted-foreground-dim line-through'
                )}
              >
                <dt class="min-w-0 truncate">{item.label}</dt>
                <dd class="flex shrink-0 items-center gap-1.5">
                  {#each item.keys as key, i (key.text)}
                    {#if i > 0}
                      <span class="text-muted-foreground text-xs" aria-hidden="true">/</span>
                    {/if}
                    <kbd
                      class={cn(
                        'bg-muted text-foreground border-border inline-flex min-w-6 items-center justify-center rounded border px-1.5 py-0.5 font-mono text-xs font-medium',
                        (item.singleKey || key.singleKey) &&
                          !shortcutPrefs.enabled &&
                          'text-muted-foreground-dim line-through'
                      )}
                    >
                      {key.text}
                    </kbd>
                  {/each}
                </dd>
              </div>
            {/each}
          </dl>
        </section>
      {/each}
    </div>

    <div class="border-separator shrink-0 border-t px-5 py-3">
      <label class="flex cursor-pointer items-center justify-between gap-3 select-none">
        <span class="min-w-0">
          <span class="text-foreground block text-sm font-medium">Single-key shortcuts</span>
          <span class="text-muted-foreground block text-xs">
            Space, Escape, arrow keys, and {apple ? '⌘' : 'Ctrl'} shortcuts stay on.
          </span>
        </span>
        <Switch
          size="sm"
          bind:checked={() => shortcutPrefs.enabled, (v) => shortcutPrefs.setEnabled(v)}
          aria-label="Single-key shortcuts"
        />
      </label>
    </div>
  </Dialog.Content>
</Dialog.Root>
