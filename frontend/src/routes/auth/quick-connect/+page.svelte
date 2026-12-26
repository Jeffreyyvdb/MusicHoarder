<script lang="ts">
  import { onMount } from 'svelte';
  import { CircleAlert, KeyRound, Loader2, RefreshCw } from '@lucide/svelte';
  import BrandMark from '#lib/components/BrandMark.svelte';
  import PublicButton from '#lib/components/landing/PublicButton.svelte';
  import { APP_HOME } from '#lib/app-home.ts';
  import { initiateQuickConnect, pollQuickConnect } from '#lib/auth/pairing-client.ts';
  import { captureFocusHandoff } from '#lib/focus-handoff.ts';

  type QcState = 'loading' | 'pending' | 'denied' | 'expired' | 'error';

  let phase = $state<QcState>('loading');
  let code = $state('');
  let secret = $state('');
  let expiresAtMs = $state<number | null>(null);
  let remainingSeconds = $state(0);
  let message = $state<string | null>(null);
  let containerEl = $state<HTMLElement | null>(null);
  let phaseHeadingEl = $state<HTMLHeadingElement | null>(null);
  let newCodeBtnRef = $state<HTMLButtonElement | HTMLAnchorElement | null>(null);

  let pollTimer: ReturnType<typeof setTimeout> | null = null;
  let countdownTimer: ReturnType<typeof setInterval> | null = null;
  let disposed = false;

  const formattedCode = $derived(code.length === 6 ? `${code.slice(0, 3)} ${code.slice(3)}` : code);

  function stopTimers() {
    if (pollTimer !== null) {
      clearTimeout(pollTimer);
      pollTimer = null;
    }
    if (countdownTimer !== null) {
      clearInterval(countdownTimer);
      countdownTimer = null;
    }
  }

  function formatCountdown(seconds: number): string {
    const mins = Math.floor(seconds / 60);
    const secs = seconds % 60;
    return `${mins}:${secs.toString().padStart(2, '0')}`;
  }

  async function pollOnce(currentSecret: string) {
    if (disposed || currentSecret !== secret || phase !== 'pending') return;
    try {
      const result = await pollQuickConnect(currentSecret);
      if (disposed || currentSecret !== secret) return;

      if (result.status === 'approved') {
        stopTimers();
        location.replace(APP_HOME);
        return;
      }
      if (result.status === 'denied') {
        const handoff = captureFocusHandoff(containerEl);
        stopTimers();
        phase = 'denied';
        message = 'This Quick Connect request was denied in web settings.';
        void handoff.moveAfterTick([() => phaseHeadingEl, () => newCodeBtnRef]);
        return;
      }
      if (result.status === 'expired') {
        const handoff = captureFocusHandoff(containerEl);
        stopTimers();
        phase = 'expired';
        message = 'This 6-digit code has expired. Request a fresh code to try again.';
        void handoff.moveAfterTick([() => phaseHeadingEl, () => newCodeBtnRef]);
        return;
      }
      const nextDelayMs =
        result.status === 'rate_limited'
          ? Math.max(5000, (result.retryAfterSeconds ?? 5) * 1000)
          : 2500;
      pollTimer = setTimeout(() => {
        void pollOnce(currentSecret);
      }, nextDelayMs);
    } catch {
      if (disposed || currentSecret !== secret) return;
      pollTimer = setTimeout(() => {
        void pollOnce(currentSecret);
      }, 4000);
    }
  }

  async function requestNewCode() {
    const handoff = captureFocusHandoff(containerEl);
    stopTimers();
    phase = 'loading';
    message = null;
    code = '';
    secret = '';
    await handoff.moveAfterTick([() => phaseHeadingEl]);
    if (disposed) return;
    try {
      const result = await initiateQuickConnect();
      if (disposed) return;
      if (!result.ok) {
        phase = 'error';
        message =
          result.code === 'too_many_attempts'
            ? 'Too many Quick Connect requests. Wait a few minutes and try again.'
            : 'Could not generate a Quick Connect code right now.';
        await handoff.moveAfterTick([() => phaseHeadingEl, () => newCodeBtnRef]);
        return;
      }
      code = result.code;
      secret = result.secret;
      // By this device's own clock, which need not agree with the server's.
      expiresAtMs = Date.now() + result.ttlSeconds * 1000;
      remainingSeconds = Math.max(0, Math.ceil((expiresAtMs - Date.now()) / 1000));
      phase = 'pending';
      await handoff.moveAfterTick([() => phaseHeadingEl, () => newCodeBtnRef]);
      if (disposed) return;

      // oxlint-disable-next-line local/no-bare-poll -- 1s local countdown display, not a network poll
      countdownTimer = setInterval(() => {
        if (expiresAtMs === null) return;
        const left = Math.max(0, Math.ceil((expiresAtMs - Date.now()) / 1000));
        remainingSeconds = left;
        if (left <= 0 && phase === 'pending') {
          const expireHandoff = captureFocusHandoff(containerEl);
          stopTimers();
          phase = 'expired';
          message = 'This 6-digit code has expired. Request a fresh code to try again.';
          void expireHandoff.moveAfterTick([() => phaseHeadingEl, () => newCodeBtnRef]);
        }
      }, 1000);

      pollTimer = setTimeout(() => {
        void pollOnce(result.secret);
      }, 2500);
    } catch {
      if (disposed) return;
      phase = 'error';
      message = 'Could not reach the server. Check your connection and try again.';
      await handoff.moveAfterTick([() => phaseHeadingEl, () => newCodeBtnRef]);
    }
  }

  onMount(() => {
    void requestNewCode();
    return () => {
      disposed = true;
      stopTimers();
    };
  });
</script>

<svelte:head>
  <title>Quick Connect · MusicHoarder</title>
  <meta name="robots" content="noindex" />
</svelte:head>

<main class="bg-background text-foreground grid min-h-dvh place-items-center px-6 py-10">
  <div bind:this={containerEl} class="w-full max-w-sm space-y-6 text-center">
    <div class="flex justify-center">
      <BrandMark class="size-11" />
    </div>

    {#if phase === 'loading'}
      <div class="space-y-2" role="status" aria-live="polite">
        <Loader2 class="text-primary mx-auto size-7 animate-spin" aria-hidden="true" />
        <h1
          bind:this={phaseHeadingEl}
          tabindex="-1"
          class="focus-ring rounded-md text-xl font-semibold"
        >
          Starting Quick Connect…
        </h1>
        <p class="text-muted-foreground text-sm">Requesting a 6-digit code from this server.</p>
      </div>
    {:else if phase === 'pending'}
      <div class="space-y-3">
        <KeyRound class="text-primary mx-auto size-8" aria-hidden="true" />
        <h1
          bind:this={phaseHeadingEl}
          tabindex="-1"
          class="focus-ring rounded-md text-xl font-semibold"
        >
          Sign in with Quick Connect
        </h1>
        <p class="text-muted-foreground text-sm">
          Open MusicHoarder in a signed-in browser, go to
          <span class="text-foreground font-medium">Settings → Account → Pair mobile app</span>, and
          enter this code:
        </p>
      </div>

      <div class="bg-muted border-border rounded-2xl border px-6 py-5">
        <p class="font-mono text-4xl font-bold tracking-widest tabular-nums">{formattedCode}</p>
        <p class="text-muted-foreground mt-2 text-xs tabular-nums">
          Expires in {formatCountdown(remainingSeconds)} · Waiting for approval…
        </p>
      </div>

      <div class="flex flex-col items-center gap-3">
        <PublicButton
          bind:ref={newCodeBtnRef}
          type="button"
          variant="ghost"
          class="text-primary hover:text-primary min-h-11 gap-1.5 px-3 text-sm font-medium underline-offset-4 hover:underline"
          onclick={() => void requestNewCode()}
        >
          <RefreshCw class="size-4" aria-hidden="true" /> Get a new code
        </PublicButton>
        <a
          href="/login"
          class="focus-ring mh-target-min text-muted-foreground hover:text-foreground inline-block rounded-sm text-sm underline underline-offset-4"
        >
          Sign in another way
        </a>
      </div>
    {:else}
      <div class="space-y-3" role="alert">
        <CircleAlert class="text-destructive-text mx-auto size-8" aria-hidden="true" />
        <h1
          bind:this={phaseHeadingEl}
          tabindex="-1"
          class="focus-ring rounded-md text-xl font-semibold"
        >
          {phase === 'denied'
            ? 'Request denied'
            : phase === 'expired'
              ? 'Code expired'
              : 'Quick Connect unavailable'}
        </h1>
        <p class="text-muted-foreground text-sm">{message}</p>
      </div>
      <div class="space-y-3">
        <PublicButton
          bind:ref={newCodeBtnRef}
          type="button"
          class="w-full"
          onclick={() => void requestNewCode()}
        >
          Get a new code
        </PublicButton>
        <a
          href="/login"
          class="focus-ring mh-target-min text-muted-foreground hover:text-foreground inline-block rounded-sm text-sm underline underline-offset-4"
        >
          Back to sign in
        </a>
      </div>
    {/if}
  </div>
</main>
