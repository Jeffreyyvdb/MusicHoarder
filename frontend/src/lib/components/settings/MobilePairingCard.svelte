<script lang="ts">
  import { Check, Copy, QrCode, RefreshCw, Smartphone } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import FieldRow from '#lib/components/settings/FieldRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import { copyText } from '#lib/components/settings/copy-text.ts';
  import { createPairingToken, respondQuickConnect } from '#lib/auth/pairing-client.ts';
  import { captureFocusHandoff } from '#lib/focus-handoff.ts';
  import { buildQrSvgData } from '#lib/qr/qr-svg.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

  let generating = $state(false);
  let pairUrl = $state<string | null>(null);
  let pairOrigin = $state<string | null>(null);
  let expiresAtMs = $state<number | null>(null);
  let remainingSeconds = $state(0);
  let qrError = $state<string | null>(null);
  let copiedLink = $state(false);
  let copyResetTimer: ReturnType<typeof setTimeout> | null = null;
  let generateQrRowRef = $state<HTMLElement | null>(null);
  let regenerateQrBtnRef = $state<HTMLButtonElement | HTMLAnchorElement | null>(null);

  let quickConnectCode = $state('');
  let quickConnectBusy = $state(false);
  let quickConnectResult = $state<{ tone: 'success' | 'error'; message: string } | null>(null);

  const qrSvg = $derived(pairUrl ? buildQrSvgData(pairUrl) : null);
  const qrExpired = $derived(pairUrl !== null && remainingSeconds <= 0);
  const quickConnectError = $derived(
    quickConnectResult?.tone === 'error' ? quickConnectResult.message : null
  );
  const quickConnectSuccess = $derived(
    quickConnectResult?.tone === 'success' ? quickConnectResult.message : null
  );

  $effect(() => () => {
    if (copyResetTimer !== null) {
      clearTimeout(copyResetTimer);
      copyResetTimer = null;
    }
  });

  $effect(() => {
    if (expiresAtMs === null) {
      remainingSeconds = 0;
      return;
    }
    const tick = () => {
      const left = Math.max(0, Math.ceil((expiresAtMs! - Date.now()) / 1000));
      remainingSeconds = left;
    };
    tick();
    // oxlint-disable-next-line local/no-bare-poll -- 1s local countdown display, not a network poll
    const timer = setInterval(tick, 1000);
    return () => clearInterval(timer);
  });

  function formatCountdown(seconds: number): string {
    const mins = Math.floor(seconds / 60);
    const secs = seconds % 60;
    return `${mins}:${secs.toString().padStart(2, '0')}`;
  }

  function formatErrorMessage(code: string): string {
    switch (code) {
      case 'too_many_attempts':
        return 'Too many attempts. Wait a few minutes and try again.';
      case 'frontend_base_url_not_configured':
        return 'Server public URL is not configured. Ask the server owner to set Frontend:PublicBaseUrl.';
      case 'invalid_or_expired_code':
        return 'That 6-digit code is invalid, expired, or was already used.';
      default:
        return 'Could not complete mobile pairing. Try again.';
    }
  }

  async function handleGenerateQr() {
    if (generating) return;
    const handoff = qrSvg ? null : captureFocusHandoff(generateQrRowRef);
    generating = true;
    qrError = null;
    copiedLink = false;
    let generated = false;
    try {
      const result = await createPairingToken();
      if (!result.ok) {
        qrError = formatErrorMessage(result.code);
        return;
      }
      pairUrl = result.pairUrl;
      pairOrigin = result.origin;
      // By this device's own clock, which need not agree with the server's.
      expiresAtMs = Date.now() + result.ttlSeconds * 1000;
      generated = true;
    } catch {
      qrError = 'Could not reach the server to generate a pairing code.';
    } finally {
      generating = false;
    }
    if (generated && handoff) {
      await handoff.moveAfterTick([() => regenerateQrBtnRef]);
    }
  }

  async function handleCopyLink() {
    if (!pairUrl) return;
    const copied = await copyText(pairUrl);
    if (copied) {
      qrError = null;
      copiedLink = true;
      liveAnnouncer.announce('Pairing link copied', {
        politeness: 'polite',
        channel: 'mobile-pairing-copy'
      });
      if (copyResetTimer !== null) {
        clearTimeout(copyResetTimer);
      }
      copyResetTimer = setTimeout(() => {
        copiedLink = false;
        copyResetTimer = null;
      }, 2000);
    } else {
      const errorMessage = `Couldn't copy the link. Copy it by hand: ${pairUrl}`;
      qrError = errorMessage;
      liveAnnouncer.announce(errorMessage, {
        politeness: 'assertive',
        channel: 'mobile-pairing-copy'
      });
    }
  }

  async function handleQuickConnectDecision(approve: boolean) {
    if (quickConnectBusy) return;
    const digits = quickConnectCode.replace(/[\s-]/g, '');
    if (!/^\d{6}$/.test(digits)) {
      quickConnectResult = {
        tone: 'error',
        message: 'Enter the 6-digit code shown in the MusicHoarder mobile app.'
      };
      return;
    }
    quickConnectBusy = true;
    quickConnectResult = null;
    try {
      const result = await respondQuickConnect(digits, approve);
      if (!result.ok) {
        quickConnectResult = {
          tone: 'error',
          message: formatErrorMessage(result.code)
        };
        return;
      }
      quickConnectCode = '';
      quickConnectResult = {
        tone: 'success',
        message:
          result.status === 'approved'
            ? 'Device approved. Your mobile app will finish signing in automatically.'
            : 'Quick Connect request denied.'
      };
    } catch {
      quickConnectResult = {
        tone: 'error',
        message: 'Could not reach the server. Try again.'
      };
    } finally {
      quickConnectBusy = false;
    }
  }
</script>

<GroupedList.Section
  headingLevel={2}
  header="Pair mobile app"
  footer="Pairing QR codes and 6-digit Quick Connect codes expire after 5 minutes and can only be used once. Approving a code signs that device in as you, so only enter one from a device in front of you."
>
  <div class="px-4 py-3">
    <p class="text-headline flex items-center gap-2 md:text-sm md:font-semibold">
      <Smartphone class="size-5 shrink-0" aria-hidden="true" /> Connect a phone or tablet
    </p>
    <p class="text-subheadline text-muted-foreground mt-0.5 md:text-xs">
      Scan a one-time QR code with your phone camera or the MusicHoarder app to configure your
      server and sign in in one step.
    </p>

    {#if qrSvg && pairUrl}
      <div class="mt-4 flex flex-col items-center gap-3">
        <div class="rounded-xl border bg-white p-3 shadow-xs {qrExpired ? 'grayscale' : ''}">
          <svg
            viewBox={qrSvg.viewBox}
            class="size-48 text-black"
            role="img"
            aria-label="QR code to pair the MusicHoarder mobile app"
          >
            <rect width={qrSvg.size} height={qrSvg.size} fill="#ffffff" />
            <path d={qrSvg.path} fill="#000000" />
          </svg>
        </div>

        {#if qrExpired}
          <StatusLine tone="error">
            This pairing QR code has expired. Generate a new one.
          </StatusLine>
        {:else}
          <p class="text-footnote text-muted-foreground tabular-nums md:text-xs">
            Expires in <span class="text-foreground font-semibold">
              {formatCountdown(remainingSeconds)}
            </span>
            {#if pairOrigin}
              · {pairOrigin}
            {/if}
          </p>
        {/if}

        <div class="flex flex-wrap items-center justify-center gap-2">
          <Button
            bind:ref={regenerateQrBtnRef}
            variant="outline"
            size="sm"
            class="min-h-11"
            onclick={handleGenerateQr}
            busy={generating}
          >
            <RefreshCw class="size-4" aria-hidden="true" />
            {qrExpired ? 'Generate new QR code' : 'Regenerate QR code'}
          </Button>
          {#if !qrExpired}
            <Button variant="ghost" size="sm" class="min-h-11" onclick={handleCopyLink}>
              {#if copiedLink}
                <Check class="size-4" aria-hidden="true" /> Copied
              {:else}
                <Copy class="size-4" aria-hidden="true" /> Copy pairing link
              {/if}
            </Button>
          {/if}
        </div>
      </div>
    {/if}

    {#if qrError}
      <div class="mt-3">
        <StatusLine tone="error">{qrError}</StatusLine>
      </div>
    {/if}
  </div>

  {#if !qrSvg}
    <ActionRow
      bind:ref={generateQrRowRef}
      label="Generate pairing QR code"
      onclick={handleGenerateQr}
      busy={generating}
    />
  {/if}

  <FieldRow label="Quick Connect code" for="quick-connect-code" error={quickConnectError}>
    {#snippet control({ describedBy, invalid })}
      <Input
        id="quick-connect-code"
        inputmode="numeric"
        autocomplete="one-time-code"
        maxlength={7}
        placeholder="123 456"
        class="font-mono tracking-widest"
        bind:value={quickConnectCode}
        oninput={() => (quickConnectResult = null)}
        aria-invalid={invalid}
        aria-describedby={describedBy}
        busy={quickConnectBusy}
        onkeydown={(e) => {
          if (e.key === 'Enter' && !quickConnectBusy) {
            e.preventDefault();
            void handleQuickConnectDecision(true);
          }
        }}
      />
    {/snippet}
  </FieldRow>

  <div class="flex flex-wrap items-center gap-2 px-4 py-3">
    <Button
      size="sm"
      class="min-h-11"
      busy={quickConnectBusy}
      onclick={() => void handleQuickConnectDecision(true)}
    >
      <QrCode class="size-4" aria-hidden="true" /> Approve code
    </Button>
    <Button
      variant="outline"
      size="sm"
      class="min-h-11"
      busy={quickConnectBusy}
      onclick={() => void handleQuickConnectDecision(false)}
    >
      Deny
    </Button>
  </div>

  {#if quickConnectSuccess}
    <div class="px-4 pb-3">
      <StatusLine tone="success">{quickConnectSuccess}</StatusLine>
    </div>
  {/if}
</GroupedList.Section>
