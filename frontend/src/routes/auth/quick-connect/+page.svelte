<script lang="ts">
  import { onMount } from 'svelte';
  import { CircleAlert, KeyRound, Loader2, RefreshCw } from '@lucide/svelte';
  import BrandMark from '#lib/components/BrandMark.svelte';
  import PublicButton from '#lib/components/landing/PublicButton.svelte';
  import { APP_HOME } from '#lib/app-home.ts';
  import { initiateQuickConnect, pollQuickConnect } from '#lib/auth/pairing-client.ts';

  type QcState = 'loading' | 'pending' | 'denied' | 'expired' | 'error';

  let phase = $state<QcState>('loading');
  let code = $state('');
  let secret = $state('');
  let expiresAtMs = $state<number | null>(null);
  let remainingSeconds = $state(0);
  let message = $state<string | null>(null);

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
        stopTimers();
        phase = 'denied';
        message = 'This Quick Connect request was denied in web settings.';
        return;
      }
      if (result.status === 'expired') {
        stopTimers();
        phase = 'expired';
        message = 'This 6-digit code has expired. Request a fresh code to try again.';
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
    stopTimers();
    phase = 'loading';
    message = null;
    code = '';
    secret = '';
    try {
      const result = await initiateQuickConnect();
      if (disposed) return;
      if (!result.ok) {
        phase = 'error';
        message =
          result.code === 'too_many_attempts'
            ? 'Too many Quick Connect requests. Wait a few minutes and try again.'
            : 'Could not generate a Quick Connect code right now.';
        return;
      }
      code = result.code;
      secret = result.secret;
      const parsedExpiry = Date.parse(result.expiresAtUtc);
      expiresAtMs = Number.isFinite(parsedExpiry)
        ? parsedExpiry
        : Date.now() + result.ttlSeconds * 1000;
      remainingSeconds = Math.max(0, Math.ceil((expiresAtMs - Date.now()) / 1000));
      phase = 'pending';

      // oxlint-disable-next-line local/no-bare-poll -- 1s local countdown display, not a network poll
      countdownTimer = setInterval(() => {
        if (expiresAtMs === null) return;
        const left = Math.max(0, Math.ceil((expiresAtMs - Date.now()) / 1000));
        remainingSeconds = left;
        if (left <= 0 && phase === 'pending') {
          stopTimers();
          phase = 'expired';
          message = 'This 6-digit code has expired. Request a fresh code to try again.';
        }
      }, 1000);

      pollTimer = setTimeout(() => {
        void pollOnce(result.secret);
      }, 2500);
    } catch {
      if (disposed) return;
      phase = 'error';
      message = 'Could not reach the server. Check your connection and try again.';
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
  <div class="w-full max-w-sm space-y-6 text-center">
    <div class="flex justify-center">
      <BrandMark class="size-11" />
    </div>

    {#if phase === 'loading'}
      <div class="space-y-2" role="status" aria-live="polite">
        <Loader2 class="text-primary mx-auto size-7 animate-spin" aria-hidden="true" />
        <h1 class="text-xl font-semibold">Starting Quick Connect…</h1>
        <p class="text-muted-foreground text-sm">Requesting a 6-digit code from this server.</p>
      </div>
    {:else if phase === 'pending'}
      <div class="space-y-3">
        <KeyRound class="text-primary mx-auto size-8" aria-hidden="true" />
        <h1 class="text-xl font-semibold">Sign in with Quick Connect</h1>
        <p class="text-muted-foreground text-sm">
          Open MusicHoarder in a signed-in browser, go to
          <span class="text-foreground font-medium">Settings → Account → Pair mobile app</span>, and
          enter this code:
        </p>
      </div>

      <div class="bg-muted border-border rounded-2xl border px-6 py-5">
        <p class="font-mono text-4xl font-bold tracking-widest tabular-nums">{formattedCode}</p>
        <p class="text-muted-foreground mt-2 text-xs tabular-nums" role="status" aria-live="polite">
          Expires in {formatCountdown(remainingSeconds)} · Waiting for approval…
        </p>
      </div>

      <div class="flex flex-col items-center gap-3">
        <button
          type="button"
          class="text-primary inline-flex min-h-11 items-center gap-1.5 text-sm font-medium underline-offset-4 hover:underline"
          onclick={() => void requestNewCode()}
        >
          <RefreshCw class="size-4" aria-hidden="true" /> Get a new code
        </button>
        <a
          href="/login"
          class="mh-target-min text-muted-foreground hover:text-foreground inline-block text-sm underline underline-offset-4"
        >
          Sign in another way
        </a>
      </div>
    {:else}
      <div class="space-y-3" role="alert">
        <CircleAlert class="text-destructive-text mx-auto size-8" aria-hidden="true" />
        <h1 class="text-xl font-semibold">
          {phase === 'denied'
            ? 'Request denied'
            : phase === 'expired'
              ? 'Code expired'
              : 'Quick Connect unavailable'}
        </h1>
        <p class="text-muted-foreground text-sm">{message}</p>
      </div>
      <div class="space-y-3">
        <PublicButton type="button" class="w-full" onclick={() => void requestNewCode()}>
          Get a new code
        </PublicButton>
        <a
          href="/login"
          class="mh-target-min text-muted-foreground hover:text-foreground inline-block text-sm underline underline-offset-4"
        >
          Back to sign in
        </a>
      </div>
    {/if}
  </div>
</main>
