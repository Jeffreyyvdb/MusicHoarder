<script lang="ts">
  import { albumTint } from '#lib/album-tint.ts';
  import type { ChatPerson } from '#lib/api-client.ts';
  import { initials } from '#lib/chat/chat-text.ts';

  // A person as a tinted circle with their initials. The tint is the album-cover hash on the
  // account id, so one person keeps one colour everywhere and nobody's is chosen by hand.
  type Props = {
    person: Pick<ChatPerson, 'id' | 'name'> | null | undefined;
    size?: number;
  };
  const { person, size = 40 }: Props = $props();

  const tint = $derived(albumTint(person?.id ?? '', person?.name ?? ''));
</script>

<span
  aria-hidden="true"
  class="grid shrink-0 place-items-center rounded-full font-semibold text-white select-none"
  style:width="{size}px"
  style:height="{size}px"
  style:font-size="{Math.max(11, Math.round(size * 0.38))}px"
  style:background-color={tint.from}
>
  {initials(person)}
</span>
