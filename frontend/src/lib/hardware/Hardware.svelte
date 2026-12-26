<script lang="ts">
  // The root of the SPEC-01 hardware skin (vendored in ./skin). Everything inside it is styled by the
  // skin, and the page-wide behaviors it relies on (haptics, opt-in sounds, keyboard-only focus
  // rings, the block caret) are installed once.
  import type { Snippet } from 'svelte';
  import './mh2-skin.css';
  import './musichoarder.css';
  import { installHardware } from './behaviors/install.ts';

  let {
    bare = false,
    children
  }: {
    /** No dotted desk behind it, and its content centred: for use on an app page. */
    bare?: boolean;
    children: Snippet;
  } = $props();

  $effect(() => {
    installHardware();
  });
</script>

<div data-skin="hardware" data-mh-bare={bare || undefined}>
  {@render children()}
</div>
