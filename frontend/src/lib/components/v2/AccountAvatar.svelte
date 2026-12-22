<script lang="ts" module>
  import { cn } from '#lib/utils.ts';

  /** Two letters for an avatar — the display name's (or the email's) first two characters. */
  export function initialsOf(name: string | null | undefined, email: string): string {
    return (name?.trim() || email).slice(0, 2).toUpperCase();
  }

  // The initials avatar is shared across account surfaces (declared in the markup below; it
  // touches only module scope, which is what lets it be exported).
  export { avatar };
</script>

{#snippet avatar(label: string, email: string, sizeClass: string)}
  <!-- Solid high-contrast initials avatar used across account surfaces. -->
  <span
    aria-hidden="true"
    class={cn(
      'grid shrink-0 place-items-center rounded-full bg-cyan-800 font-semibold text-white select-none',
      sizeClass
    )}
  >
    {initialsOf(label, email)}
  </span>
{/snippet}
