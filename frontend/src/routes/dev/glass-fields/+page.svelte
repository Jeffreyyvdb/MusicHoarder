<!-- The app's text fields over colour, for perf/src/web/glass-fields-probe.ts. `vite dev` only (+page.ts). -->
<script lang="ts">
  import { Mail, Plus } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Textarea } from '#lib/components/ui/textarea/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import * as InputGroup from '#lib/components/ui/input-group/index.ts';

  let plain = $state('');
  let typed = $state('hollis@example.com');
  let note = $state('A few lines\nof notes.');
  let query = $state('');
  let typedQuery = $state('Aphex Twin');
  let url = $state('');
  let cleared = $state(0);
  let submitted = $state('');
  let rows = $state(Array.from({ length: 80 }, (_, i) => `value ${i + 1}`));
</script>

<div
  class="min-h-screen p-10"
  style="background: linear-gradient(135deg, #ff6b6b 0%, #feca57 25%, #48dbfb 50%, #1dd1a1 75%, #5f27cd 100%)"
>
  <p class="max-w-xl text-lg font-semibold text-black/80">
    Glass fields probe. Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod
    tempor incididunt ut labore et dolore magna aliqua.
  </p>

  <form
    class="mt-8 grid max-w-2xl gap-4"
    onsubmit={(e) => {
      e.preventDefault();
      submitted = new FormData(e.currentTarget).get('named') as string;
    }}
  >
    <Input data-probe="plain" placeholder="Plain" bind:value={plain} name="named" />
    <Input data-probe="typed" type="email" bind:value={typed} aria-label="Email" />
    <Input data-probe="invalid" aria-invalid="true" value="not valid" aria-label="Invalid" />
    <Input data-probe="disabled" disabled placeholder="Disabled" />
    <Input data-probe="search-type" type="search" placeholder="Input type=search" />
    <Input data-probe="file" type="file" />
    <div class="flex items-center gap-2" data-probe="flex-row">
      <Input data-probe="flex" class="min-w-0 flex-1 font-mono" placeholder="flex-1 font-mono" />
      <Button data-probe="flex-button" variant="gray">Go</Button>
    </div>
    <Input data-probe="radius" class="mt-2 h-12 rounded-2xl" placeholder="h-12 rounded-2xl mt-2" />
    <Textarea data-probe="textarea" rows={4} bind:value={note} aria-label="Notes" />
    <Textarea data-probe="textarea-invalid" aria-invalid="true" placeholder="Invalid textarea" />

    <InputGroup.Root data-probe="group">
      <InputGroup.Addon><Mail /></InputGroup.Addon>
      <InputGroup.Input
        data-probe="group-input"
        bind:value={url}
        placeholder="Paste a link"
        aria-label="Link"
      />
      <InputGroup.Addon align="inline-end">
        <InputGroup.Button
          data-probe="group-button"
          onclick={() => (cleared += 1)}
          aria-label="Add"
        >
          <Plus />
        </InputGroup.Button>
      </InputGroup.Addon>
    </InputGroup.Root>
    <InputGroup.Root data-probe="group-invalid">
      <InputGroup.Input aria-invalid="true" value="bad" aria-label="Bad" />
    </InputGroup.Root>
    <InputGroup.Root data-probe="group-textarea">
      <InputGroup.Textarea placeholder="Group textarea" aria-label="Group notes" />
    </InputGroup.Root>

    <SearchField
      data-probe="search"
      bind:value={query}
      label="Search songs"
      onclear={() => (cleared += 1)}
    />
    <SearchField data-probe="search-typed" bind:value={typedQuery} label="Search artists" />
    <button type="submit" data-probe="submit" class="w-fit rounded bg-black px-3 py-1 text-white">
      Submit
    </button>
  </form>

  <p class="mt-6 text-black">
    plain: <span data-probe="v-plain">{plain}</span> · typed:
    <span data-probe="v-typed">{typed}</span> · note: <span data-probe="v-note">{note}</span> ·
    query: <span data-probe="v-query">{query}</span> · url:
    <span data-probe="v-url">{url}</span> · cleared: <span data-probe="v-cleared">{cleared}</span>
    · submitted: <span data-probe="v-submitted">{submitted}</span>
  </p>

  <div class="mt-10 grid max-w-2xl grid-cols-2 gap-3" data-probe="many">
    {#each rows as _, i (i)}
      <Input aria-label="Row {i + 1}" bind:value={rows[i]} />
    {/each}
  </div>
</div>
