<script lang="ts">
  import { glassSlider } from '#lib/glass/glass-controls.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import VolumeSlider from './VolumeSlider.svelte';

  /**
   * Volume inside Now Playing: under the lg column's transport, and in the footer from md with a
   * mouse or trackpad. Now Playing hides the mini player — which is where the desktop volume lives
   * — so without this a desktop listener had to close the overlay to turn it down. Pointer-fine
   * only (the caller hides it on touch): iOS ignores `audio.volume`, and Apple
   * discourages an in-app volume slider on touch devices. Drawn with transforms and pointer
   * handlers, not a bits-ui Slider, for the same reflow reason as the scrubber.
   */
</script>

<VolumeSlider player={playerStore} glass={glassSlider} />
