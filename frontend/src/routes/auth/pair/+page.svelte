<script lang="ts">
  import { onMount } from 'svelte';
  import { CircleAlert, Loader2, Smartphone } from '@lucide/svelte';
  import BrandMark from '#lib/components/BrandMark.svelte';
  import PublicButton from '#lib/components/landing/PublicButton.svelte';
  import { APP_HOME } from '#lib/app-home.ts';
  import { exchangePairingToken } from '#lib/auth/pairing-client.ts';
  import { isNativeShell } from '#lib/native/shell.ts';

  type PairState = 'checking' | 'confirm' | 'exchanging' | 'error';

  let phase = $state<PairState>('checking');
  let token = $state<string | null>(null);
  let errorMessage = $state<string | null>(null);
  let originLabel = $state('');

  async function completePairing(rawToken: string) {
    phase = 'exchanging';
    errorMessage = null;
    try {
      const result = await exchangePairingToken(rawToken);
      if (result.ok) {
        location.replace(APP_HOME);
        return;
      }
      phase = 'error';
      errorMessage =
        result.code === 'too_many_attempts'
          ? 'Too many pairing attempts. Wait a few minutes and try again.'
          : 'That pairing QR code has expired or was already used. Generate a new QR code in web settings and scan it again.';
    } catch {
      phase = 'error';
      errorMessage =
        'Could not reach the server to finish pairing. Check your connection and try again.';
    }
  }

  onMount(() => {
    originLabel = location.origin;
    const params = new URLSearchParams(location.search);
    const rawToken = params.get('token')?.trim() ?? '';
    const fromNative = params.get('source') === 'native';

    if (!rawToken) {
      location.replace('/login?error=pair');
      return;
    }

    token = rawToken;

    // Only auto-exchange when opened by the verified native Capacitor shell handoff.
    // Outside the native shell, require explicit user confirmation so a crafted link cannot
    // silently sign a browser into an unexpected account.
    if (isNativeShell() && fromNative) {
      void completePairing(rawToken);
      return;
    }

    phase = 'confirm';
  });
</script>

<svelte:head>
  <title>Pair device · MusicHoarder</title>
  <meta name="robots" content="noindex" />
</svelte:head>

<main class="bg-background text-foreground grid min-h-dvh place-items-center px-6 py-10">
  <div class="w-full max-w-sm space-y-6 text-center">
    <div class="flex justify-center">
      <BrandMark class="size-11" />
    </div>

    {#if phase === 'checking' || phase === 'exchanging'}
      <div class="space-y-2" role="status" aria-live="polite">
        <Loader2 class="text-primary mx-auto size-7 animate-spin" aria-hidden="true" />
        <h1 class="text-xl font-semibold">Signing you in…</h1>
        <p class="text-muted-foreground text-sm">
          Finishing pairing with {originLabel || 'your MusicHoarder server'}.
        </p>
      </div>
    {:else if phase === 'confirm'}
      <div class="space-y-3">
        <Smartphone class="text-primary mx-auto size-8" aria-hidden="true" />
        <h1 class="text-xl font-semibold">Pair this device?</h1>
        <p class="text-muted-foreground text-sm">
          Confirm to sign in to <span class="text-foreground font-medium">{originLabel}</span> using this
          one-time pairing code.
        </p>
      </div>
      <div class="space-y-3">
        <PublicButton
          type="button"
          class="w-full"
          onclick={() => {
            if (token) void completePairing(token);
          }}
        >
          Confirm sign-in
        </PublicButton>
        <a
          href="/login"
          class="mh-target-min text-muted-foreground hover:text-foreground inline-block text-sm underline underline-offset-4"
        >
          Cancel and go to sign in
        </a>
      </div>
    {:else}
      <div class="space-y-3" role="alert">
        <CircleAlert class="text-destructive-text mx-auto size-8" aria-hidden="true" />
        <h1 class="text-xl font-semibold">Pairing didn’t work</h1>
        <p class="text-muted-foreground text-sm">{errorMessage}</p>
      </div>
      <div class="space-y-3">
        <PublicButton href="/login" class="w-full">Go to sign in</PublicButton>
      </div>
    {/if}
  </div>
</main>
