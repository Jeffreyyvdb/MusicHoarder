<script lang="ts" module>
  // The kit's glyphs, from IBM's Carbon set (Apache-2.0, ./CARBON-LICENSE), inlined as path data so it needs no
  // React icon package. Only the ones the devices print.
  const paths = {
    maximize: [
      'M20 2V4h6.586L18 12.586 19.414 14 28 5.414V12h2V2H20z',
      'M14 19.414 12.586 18 4 26.586V20H2V30H12V28H5.414L14 19.414z'
    ]
  } as const;

  export type IconName = keyof typeof paths;
</script>

<script lang="ts">
  let { name }: { name: IconName } = $props();
</script>

<span data-kit="icon" data-icon={name} aria-hidden="true">
  <svg viewBox="0 0 32 32" width="16" height="16" fill="currentColor" focusable="false">
    {#each paths[name] as d (d)}<path {d} />{/each}
  </svg>
</span>
