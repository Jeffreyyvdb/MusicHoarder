<script lang="ts">
  import { ChevronDown, ChevronsUp, ChevronUp, Trash2 } from '@lucide/svelte';
  import { RowActionMenuShell, type RowAction } from '#lib/components/ui/row-action-menu/index.ts';
  import { mediaAppearance, useSkinOverride } from '#lib/hardware/hardware-mode.svelte.ts';
  import type { PlayerSong } from '#lib/stores/player.svelte.ts';
  import { queueRowMoveCapabilities, type QueueSectionBounds } from './queue-row-actions.ts';

  /**
   * Single-pointer actions for an editable queue row (WCAG 2.2 SC 2.5.7 / G219): Move up, Move
   * down, Move to top, and Remove from queue. Lazy-mounted on first open (like `TrackRowMenu`) so
   * queue scrolling never pays for idle menu portals.
   */
  type Props = {
    song: PlayerSong;
    pos: number;
    section: QueueSectionBounds;
    onmove: (to: number) => void;
    onremove: () => void;
  };
  const { song, pos, section, onmove, onremove }: Props = $props();

  const skinForced = useSkinOverride();

  let suppressAutoFocus = false;

  function runMove(to: number) {
    // Let NowPlayingQueue return focus to the moved row's menu trigger instead of bits-ui
    // restoring focus to the pre-move DOM position.
    suppressAutoFocus = true;
    onmove(to);
  }

  function runRemove() {
    // Let NowPlayingQueue hand focus to a sibling row or empty-state anchor instead of bits-ui
    // trying to refocus the unmounted trigger.
    suppressAutoFocus = true;
    onremove();
  }

  function handleCloseAutoFocus(e: Event) {
    if (!suppressAutoFocus) return;
    e.preventDefault();
    suppressAutoFocus = false;
  }

  const groups = $derived.by((): RowAction[][] => {
    const caps = queueRowMoveCapabilities(pos, section);
    const reorder: RowAction[] = [];
    if (caps.canMoveUp) {
      reorder.push({ label: 'Move up', icon: ChevronUp, run: () => runMove(pos - 1) });
    }
    if (caps.canMoveDown) {
      reorder.push({ label: 'Move down', icon: ChevronDown, run: () => runMove(pos + 1) });
    }
    if (caps.canMoveToTop) {
      reorder.push({ label: 'Move to top', icon: ChevronsUp, run: () => runMove(section.start) });
    }
    const removal: RowAction[] = [
      { label: 'Remove from queue', icon: Trash2, run: runRemove, destructive: true }
    ];
    return [reorder, removal].filter((group) => group.length > 0);
  });
</script>

<!-- z-[70]: above Now Playing's z-60 overlay; mediaAppearance() keeps it dark unless skinned. -->
<RowActionMenuShell
  {groups}
  triggerLabel="Actions for {song.title}"
  triggerProps={{ 'data-queue-menu': pos, 'data-drag-ignore': '' }}
  contentClass={['z-[70] w-52', mediaAppearance(skinForced())]}
  sheetTitle={song.title}
  sheetDescription={song.artist}
  sheetClass={mediaAppearance(skinForced())}
  nested
  onCloseAutoFocus={handleCloseAutoFocus}
/>
