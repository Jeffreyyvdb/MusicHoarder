<script lang="ts">
  import { chevronRightIcon } from '#lib/components/public-icons.svelte';
  import CommandBlock from '#lib/components/landing/CommandBlock.svelte';
  import LandingSection from '#lib/components/landing/LandingSection.svelte';
  import {
    composeSnippet,
    githubUrl,
    quickstartSteps
  } from '#lib/components/landing/landing-content.ts';
</script>

<LandingSection
  id="quickstart"
  eyebrow="Self-host"
  title="Up and running in three steps."
  lead="No account and no subscription. Grab two files, point them at two folders and open a browser. An AcoustID key is optional, but sharpens matching."
>
  <div class="mt-12 grid grid-cols-1 items-start gap-10 md:mt-16 lg:grid-cols-[1fr_1.1fr]">
    <ol class="flex flex-col gap-8">
      {#each quickstartSteps as step, i (step.title)}
        <li class="flex gap-4">
          <span
            class="bg-muted text-foreground text-body grid size-11 shrink-0 place-items-center rounded-full font-semibold"
            aria-hidden="true"
          >
            {i + 1}
          </span>
          <div class="min-w-0 pt-2">
            <h3 class="text-[1.1875rem] leading-[1.26] font-semibold">{step.title}</h3>
            <p class="text-muted-foreground text-subheadline mt-2 leading-[1.4] text-pretty">
              {step.body}
            </p>
          </div>
        </li>
      {/each}
    </ol>

    <div class="min-w-0">
      <CommandBlock text={composeSnippet} label="docker-compose.yml" />
      <p class="text-muted-foreground text-subheadline mt-4 leading-[1.4]">
        Abridged — the full compose file, with Postgres, the environment and health checks, lives in
        the repository.
        <a
          href={githubUrl}
          target="_blank"
          rel="noopener noreferrer"
          class="group text-primary focus-ring inline-flex items-center font-medium whitespace-nowrap pointer-coarse:min-h-11"
        >
          <span class="mh-inline-link group-hover:decoration-2 group-focus-visible:decoration-2">
            docker-compose.yml
          </span>
          {@render chevronRightIcon('size-4')}
        </a>
      </p>
    </div>
  </div>
</LandingSection>
