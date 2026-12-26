<script lang="ts">
  import { Check, Copy, Pause, Play, QrCode, RefreshCw, Smartphone } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import FieldRow from '#lib/components/settings/FieldRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import { copyText } from '#lib/components/settings/copy-text.ts';
  import { createPairingToken, respondQuickConnect } from '#lib/auth/pairing-client.ts';
  import { usePairingCountdown } from '#lib/hooks/pairing-countdown.svelte.ts';
  import { buildQrSvgData } from '#lib/qr/qr-svg.ts';

  let generating = $state(false);
  let pairUrl = $state<string | null>(null);
  let pairOrigin = $state<string | null>(null);
  let qrError = $state<string | null>(null);
  let copiedLink = $state(false);

  let quickConnectCode = $state('');
  let quickConnectBusy = $state(false);
  let quickConnectResult = $state<{ tone: 'success' | 'error'; message: string } | null>(null);

  const countdown = usePairingCountdown({
    kind: 'pairing-qr',
    channel: 'mobile-pairing-countdown'
  });

  const qrSvg = $derived(pairUrl ? buildQrSvgData(pairUrl) : null);
  const qrExpired = $derived(pairUrl !== null && countdown.expired);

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
    generating = true;
    qrError = null;
    copiedLink = false;
    try {
      const result = await createPairingToken();
      if (!result.ok) {
        qrError = formatErrorMessage(result.code);
        return;
      }
      pairUrl = result.pairUrl;
      pairOrigin = result.origin;
      countdown.start(result.ttlSeconds);
    } catch {
      qrError = 'Could not reach the server to generate a pairing code.';
    } finally {
      generating = false;
    }
  }

  async function handleCopyLink() {
    if (!pairUrl) return;
    const copied = await copyText(pairUrl);
    if (copied) {
      copiedLink = true;
      setTimeout(() => {
        copiedLink = false;
      }, 2000);
    } else {
      qrError = `Couldn't copy the link. Copy it by hand: ${pairUrl}`;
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
          <StatusLine tone="error" role={null}>
            This pairing QR code has expired. Generate a new one.
          </StatusLine>
        {:else}
          <p class="text-footnote text-muted-foreground tabular-nums md:text-xs">
            {#if countdown.paused}
              Expires at <span class="text-foreground font-semibold">
                {countdown.formattedExpiryTime}
              </span>
            {:else}
              Expires in <span class="text-foreground font-semibold">
                {countdown.formattedRemaining}
              </span>
            {/if}
            {#if pairOrigin}
              · {pairOrigin}
            {/if}
          </p>
        {/if}

        <div class="flex flex-wrap items-center justify-center gap-2">
          <Button
            variant="outline"
            size="sm"
            class="min-h-11"
            onclick={handleGenerateQr}
            disabled={generating}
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
            <Button variant="ghost" size="sm" class="min-h-11" onclick={countdown.togglePaused}>
              {#if countdown.paused}
                <Play class="size-4" aria-hidden="true" /> Resume countdown
              {:else}
                <Pause class="size-4" aria-hidden="true" /> Pause countdown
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
    <ActionRow label="Generate pairing QR code" onclick={handleGenerateQr} busy={generating} />
  {/if}

  <FieldRow label="Quick Connect code" for="quick-connect-code">
    {#snippet control({ describedBy })}
      <Input
        id="quick-connect-code"
        inputmode="numeric"
        autocomplete="one-time-code"
        maxlength={7}
        placeholder="123 456"
        class="font-mono tracking-widest"
        bind:value={quickConnectCode}
        oninput={() => (quickConnectResult = null)}
        aria-describedby={describedBy}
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
      disabled={quickConnectBusy}
      onclick={() => void handleQuickConnectDecision(true)}
    >
      <QrCode class="size-4" aria-hidden="true" /> Approve code
    </Button>
    <Button
      variant="outline"
      size="sm"
      class="min-h-11"
      disabled={quickConnectBusy}
      onclick={() => void handleQuickConnectDecision(false)}
    >
      Deny
    </Button>
  </div>

  {#if quickConnectResult}
    <div class="px-4 pb-3">
      <StatusLine tone={quickConnectResult.tone}>{quickConnectResult.message}</StatusLine>
    </div>
  {/if}
</GroupedList.Section>
