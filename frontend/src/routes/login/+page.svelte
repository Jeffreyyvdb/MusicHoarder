<script lang="ts">
  import { page } from '$app/state';
  import { untrack } from 'svelte';
  import PublicButton from '#lib/components/landing/PublicButton.svelte';
  import BrandMark from '#lib/components/BrandMark.svelte';
  import {
    SegmentedControl,
    tabpanelProps,
    type SegmentedControlItem
  } from '#lib/components/ui/segmented-control/index.ts';
  import {
    completeAdminSetup,
    loginWithPasskey,
    loginWithPassword,
    PasskeyRefusedError,
    requestMagicLink
  } from '#lib/auth/login-client.ts';
  import { signInAsDemo } from '#lib/auth/demo-login.ts';
  import { isPasskeyAutofillSupported, isPasskeySupported } from '#lib/webauthn-client.ts';
  import { isHomeScreenWebApp } from '#lib/hooks/viewport-insets.svelte.ts';
  import { isNativeShell } from '#lib/native/shell.ts';
  import { noteAppSignInRequested } from '#lib/native/app-sign-in.ts';
  import { isIosDevice } from '#lib/ios-safari.ts';
  import { captureFocusHandoff } from '#lib/focus-handoff.ts';
  import { APP_HOME } from '#lib/app-home.ts';
  import {
    CircleAlert,
    CircleCheck,
    Eye,
    EyeOff,
    KeyRound,
    Loader2,
    Lock,
    Mail,
    Play,
    Sparkles,
    UserPlus
  } from '@lucide/svelte';
  import type { PageData } from './$types';

  let { data }: { data: PageData } = $props();

  // After sign-in, land on the app home — shared with the magic-link callback and the
  // landing-page CTAs so every door opens onto the same screen.
  const landingRoute = () => APP_HOME;

  // Hard navigation, not `goto`: the (app) group's stores are module singletons, and in
  // ?switch mode a soft nav would carry the previous account's data into the new session.
  const enterApp = () => location.assign(landingRoute());

  // The magic-link callback bounces a dead link back here with a code. Codes, not free text: the
  // page must not render whatever a crafted ?error= says.
  const CALLBACK_ERRORS: Record<string, string> = {
    link: 'That sign-in link has expired or was already used. Enter your email to get a new one.',
    pair: 'That pairing code has expired or was already used. Generate a new QR code in web settings and try again.',
    signin: "Sign-in didn't go through. Try again, or ask for a new link."
  };

  const callbackError = page.url.searchParams.get('error');

  const MIN_PASSWORD_LENGTH = 12;

  type LoginMethod = 'email' | 'password';
  const LOGIN_METHOD_STORAGE_KEY = 'mh_login_method';
  const LOGIN_METHOD_ITEMS: SegmentedControlItem<LoginMethod>[] = [
    { value: 'email', label: 'Email link' },
    { value: 'password', label: 'Password' }
  ];

  let loginMethod = $state<LoginMethod>('email');
  let email = $state('');
  let emailError = $state<string | null>(null);
  let displayName = $state('');
  let password = $state('');
  let passwordError = $state<string | null>(null);
  let showPassword = $state(false);
  let isSending = $state(false);
  let isSubmittingPassword = $state(false);
  let isCreatingAdmin = $state(false);
  let setupLockedByServer = $state(false);
  let setupFormEl = $state<HTMLFormElement | null>(null);
  let passkeyButtonEl = $state<HTMLButtonElement | HTMLAnchorElement | null>(null);
  let resultAlertEl = $state<HTMLParagraphElement | null>(null);
  let result = $state<
    | null
    | { ok: true; sent: true; magicLinkUrl?: string | null; magicLinkInLogs?: boolean }
    | { ok: false; message: string }
  >(
    callbackError
      ? { ok: false, message: CALLBACK_ERRORS[callbackError] ?? CALLBACK_ERRORS.signin }
      : null
  );
  let isStartingDemo = $state(false);
  let isPasskeyLogin = $state(false);
  let passkeySupported = $state(false);

  const isSetupMode = $derived(data.setupRequired && !data.switching && !setupLockedByServer);
  const passwordEnabled = $derived(data.passwordLoginEnabled || setupLockedByServer);
  // An iOS Home Screen app has its own cookie jar and never receives links — an emailed sign-in
  // link always opens in Safari — so inside it a passkey is the way in. The native app shell does
  // receive them (the link's page hands the token over through `musichoarder://auth`), so there
  // email leads as it does in a browser.
  let inIosHomeScreenApp = $state(false);
  // The server render cannot know either of those. Everywhere but the installed iOS app the
  // order is the server's (email first), so the form and the demo show from the first paint —
  // on a cold start over a weak signal the bundle can take seconds — and only the passkey
  // button waits, invisibly holding its place so nothing shifts when it appears. The installed
  // iOS app puts the passkey first instead; app.html's inline script marks it before the first
  // paint, and there the actions wait for the client (a frame or two, from the cached bundle)
  // rather than painting one order and flipping to the other as a finger reaches for it.
  let ready = $state(false);

  $effect(() => {
    passkeySupported = isPasskeySupported();
    inIosHomeScreenApp = isHomeScreenWebApp() && isIosDevice();
    try {
      const saved = localStorage.getItem(LOGIN_METHOD_STORAGE_KEY);
      if (saved === 'email' || saved === 'password') {
        loginMethod = saved;
      }
    } catch {
      // ignore storage access errors in private browsing
    }
    ready = true;
  });

  // A deleted account's songs leave this phone. Loaded only in the app: a browser keeps none.
  $effect(() => {
    if (!isNativeShell()) return;
    void import('#lib/auth/deleted-accounts.ts').then((m) => m.removeDeletedAccounts(null));
  });

  function handleLoginMethodChange(next: LoginMethod) {
    loginMethod = next;
    emailError = null;
    passwordError = null;
    result = null;
    try {
      localStorage.setItem(LOGIN_METHOD_STORAGE_KEY, next);
    } catch {
      // ignore storage access errors in private browsing
    }
  }

  // Passkey autofill: while the page is open, a pending conditional request lets the browser offer
  // the account's passkeys in the email field's suggestions (`autocomplete="email webauthn"`).
  // Picking one signs in without the email round trip. Only one WebAuthn request (and one
  // challenge cookie) can be in flight, so the passkey button stops it first and starts it again
  // afterwards. These are plain variables, not state: nothing renders from them, and the effect
  // that starts autofill must not re-run when they change.
  let autofill: AbortController | null = null;
  let buttonCeremony = false;
  let pageClosed = false;

  async function startPasskeyAutofill() {
    if (autofill || buttonCeremony || pageClosed || isSetupMode) return;
    // Claimed before the first await, so a stop (the button, leaving the page) or a second start
    // during the capability check sees it and aborts it or backs off.
    const controller = new AbortController();
    autofill = controller;
    let again = false;
    try {
      if (!(await isPasskeyAutofillSupported()) || controller.signal.aborted) return;
      await loginWithPasskey({ mediation: 'conditional', signal: controller.signal });
      enterApp();
    } catch (err) {
      if (controller.signal.aborted) return;
      if (err instanceof PasskeyRefusedError) {
        // A passkey was picked and the server refused it: say so, like the button does, and offer
        // the passkeys again so the right one can be picked.
        result = { ok: false, message: err.message };
        again = true;
      }
      // Anything else (the browser ended the wait, the network failed) waits for the email field
      // to be focused again: starting over at once could repeat a failing request without end.
    } finally {
      if (autofill === controller) autofill = null;
    }
    if (again) void startPasskeyAutofill();
  }

  function stopPasskeyAutofill() {
    autofill?.abort();
    autofill = null;
  }

  $effect(() => {
    untrack(() => void startPasskeyAutofill());
    return () => {
      pageClosed = true;
      stopPasskeyAutofill();
    };
  });

  // The prominent action is the one that can actually finish here (HIG buttons: the most likely
  // action gets the prominent style). In the installed iOS app that is the passkey — an emailed
  // link would sign in Safari, not this app — so it moves first and takes the fill, and email
  // steps down to a gray button with the reason beside it. Everywhere else email leads.
  const passkeyFirst = $derived(inIosHomeScreenApp && passkeySupported);

  // The send button stays enabled at rest — a dimmed main action reads as broken — so an empty or
  // mistyped address is caught here, with the reason next to the field.
  function emailProblem(
    value: string,
    context: 'magic' | 'setup' | 'password' = 'magic'
  ): string | null {
    if (!value) {
      if (context === 'setup') return 'Enter an email address for your admin account.';
      if (context === 'password') return 'Enter your email address.';
      return 'Enter your email address to get a sign-in link.';
    }
    if (!/^[^\s@]+@[^\s@]+$/.test(value)) return "That doesn't look like an email address.";
    return null;
  }

  function onEmailInput() {
    result = null;
    emailError = null;
  }

  function onPasswordInput() {
    result = null;
    passwordError = null;
  }

  async function handleSetupSubmit(event: SubmitEvent) {
    event.preventDefault();
    if (isCreatingAdmin) return;
    const trimmedEmail = email.trim();
    emailError = emailProblem(trimmedEmail, 'setup');
    if (emailError) {
      document.getElementById('setup-email')?.focus();
      return;
    }
    if (password.length < MIN_PASSWORD_LENGTH) {
      passwordError = `Password must be at least ${MIN_PASSWORD_LENGTH} characters.`;
      document.getElementById('setup-password')?.focus();
      return;
    }

    const handoff = captureFocusHandoff(setupFormEl);
    isCreatingAdmin = true;
    result = null;
    passwordError = null;
    try {
      const r = await completeAdminSetup({
        email: trimmedEmail,
        displayName,
        password
      });
      if (r.ok) {
        enterApp();
        return;
      }
      if (r.status === 409 || r.code === 'setup_already_completed') {
        setupLockedByServer = true;
        password = '';
        result = {
          ok: false,
          message: 'An admin account has already been created. Sign in below.'
        };
        void handoff.moveAfterTick([
          () => document.getElementById('login-email'),
          () => passkeyButtonEl,
          () => resultAlertEl
        ]);
        return;
      }
      const messages: Record<string, string> = {
        invalid_email: "That doesn't look like an email address.",
        email_in_use: 'That email address is already assigned to another account.',
        display_name_too_long: 'Display name must be 100 characters or fewer.',
        password_too_short: `Password must be at least ${MIN_PASSWORD_LENGTH} characters.`,
        password_too_long: 'Password is too long.'
      };
      result = {
        ok: false,
        message: messages[r.code] ?? 'Could not create the admin account. Please try again.'
      };
    } catch {
      result = {
        ok: false,
        message: "Couldn't reach the server. Check your connection and try again."
      };
    } finally {
      isCreatingAdmin = false;
    }
  }

  async function handlePasswordLoginSubmit(event: SubmitEvent) {
    event.preventDefault();
    if (isSubmittingPassword) return;
    const trimmedEmail = email.trim();
    emailError = emailProblem(trimmedEmail, 'password');
    if (emailError) {
      document.getElementById('login-email')?.focus();
      return;
    }
    if (!password) {
      passwordError = 'Enter your password.';
      document.getElementById('login-password')?.focus();
      return;
    }

    isSubmittingPassword = true;
    result = null;
    passwordError = null;
    try {
      const r = await loginWithPassword({ email: trimmedEmail, password });
      if (r.ok) {
        enterApp();
        return;
      }
      if (r.status === 429 || r.code === 'too_many_attempts') {
        result = {
          ok: false,
          message: 'Too many failed sign-in attempts. Wait a few minutes and try again.'
        };
      } else {
        result = {
          ok: false,
          message: 'Invalid email or password.'
        };
      }
    } catch {
      result = {
        ok: false,
        message: "Couldn't reach the server. Check your connection and try again."
      };
    } finally {
      isSubmittingPassword = false;
    }
  }

  async function sendMagicLink() {
    if (isSending) return;
    const value = email.trim();
    emailError = emailProblem(value, 'magic');
    if (emailError) {
      document.getElementById('login-email')?.focus();
      return;
    }
    isSending = true;
    result = null;
    try {
      const fromApp = isNativeShell();
      const r = await requestMagicLink(value, { fromApp });
      if (r.ok) {
        // The app takes the link's token only while this web view is waiting for one.
        if (fromApp) noteAppSignInRequested();
        result = {
          ok: true,
          sent: true,
          magicLinkUrl: r.magicLinkUrl,
          magicLinkInLogs: r.magicLinkInLogs
        };
      } else {
        // The API logs why; the person signing in can't act on "check the mail provider".
        result = {
          ok: false,
          message:
            "Couldn't send the sign-in email. Ask whoever runs this server to check its email settings."
        };
      }
    } catch {
      // requestMagicLink only throws when the request never got an answer.
      result = {
        ok: false,
        message: "Couldn't reach the server. Check your connection and try again."
      };
    } finally {
      isSending = false;
    }
  }

  async function handlePasskeyLogin() {
    if (isPasskeyLogin) return;
    buttonCeremony = true;
    stopPasskeyAutofill();
    isPasskeyLogin = true;
    result = null;
    let signedIn = false;
    try {
      await loginWithPasskey();
      signedIn = true;
      enterApp();
    } catch (err) {
      result = {
        ok: false,
        message: err instanceof Error ? err.message : 'Passkey sign-in failed.'
      };
    } finally {
      isPasskeyLogin = false;
      buttonCeremony = false;
      if (!signedIn) void startPasskeyAutofill();
    }
  }

  async function handleSubmit(event: SubmitEvent) {
    event.preventDefault();
    await sendMagicLink();
  }

  async function handleTryDemo() {
    if (isStartingDemo) return;
    isStartingDemo = true;
    try {
      await signInAsDemo();
      enterApp();
    } catch (err) {
      result = {
        ok: false,
        message: err instanceof Error ? err.message : 'Could not start demo session.'
      };
    } finally {
      isStartingDemo = false;
    }
  }

  // Leaving "Add an account" without adding one (HIG modality: a modal view always has an obvious
  // way out; the installed app has no browser Back). Back where they came from when that was a
  // page of this app — Settings › Account or the account sheet — else the app home. No identity
  // changed, so the app's module state is still right for the page it returns to.
  function cancelSwitch() {
    let fromThisApp = false;
    try {
      fromThisApp =
        document.referrer !== '' && new URL(document.referrer).origin === location.origin;
    } catch {
      // an unparsable referrer: treat as none
    }
    if (fromThisApp && history.length > 1) history.back();
    else location.assign(landingRoute());
  }

  // iOS sign-in proportions: 50pt filled fields and capsule buttons with headline labels on a
  // phone (growing and wrapping when Dynamic Type reaches 200%); the desktop card keeps a 40px
  // baseline height that can still wrap and grow at 200% text zoom.
  const BIG =
    'min-h-[50px] h-auto w-full rounded-full px-5 py-2.5 text-headline md:min-h-10 md:py-2 md:text-sm md:font-medium';

  const INPUT_CLASS =
    'bg-input border-control-border focus-visible:border-ring focus-ring aria-invalid:ring-ring-destructive aria-invalid:border-border-destructive text-body placeholder:text-muted-foreground h-auto min-h-[50px] w-full min-w-0 rounded-xl border px-4 py-2 transition-colors disabled:pointer-events-none disabled:cursor-not-allowed disabled:opacity-50 aria-busy:cursor-not-allowed aria-busy:opacity-50 aria-invalid:ring-3 md:h-10 md:min-h-0 md:rounded-lg md:px-3 md:py-1 md:text-sm';

  // Until the client has decided, the action blocks are hidden only inside the installed iOS app
  // (app.html's inline script marks it with `data-mh-ios-app` before the first paint).
  const waiting = $derived(ready ? '' : 'in-data-mh-ios-app:invisible');
</script>

<svelte:head>
  <title>
    {isSetupMode ? 'Create admin account' : data.switching ? 'Add an account' : 'Sign in'} · MusicHoarder
  </title>
</svelte:head>

{#snippet passkeyButton(prominent: boolean)}
  <PublicButton
    bind:ref={passkeyButtonEl}
    type="button"
    variant={prominent ? 'default' : 'gray'}
    size="default"
    class={BIG}
    onclick={handlePasskeyLogin}
    busy={isPasskeyLogin}
  >
    {#if isPasskeyLogin}
      <Loader2 class="size-5 animate-spin md:size-4" />
      Waiting for passkey…
    {:else}
      <KeyRound class="size-5 md:size-4" />
      Sign in with a passkey
    {/if}
  </PublicButton>
{/snippet}

{#snippet divider()}
  <div class="text-footnote text-muted-foreground flex items-center gap-3" aria-hidden="true">
    <span class="bg-separator h-(--hairline) flex-1"></span>
    or
    <span class="bg-separator h-(--hairline) flex-1"></span>
  </div>
{/snippet}

{#snippet emailForm(prominent: boolean)}
  <form onsubmit={handleSubmit} class="flex flex-col gap-3" novalidate>
    <div class="flex flex-col gap-1.5">
      <label for="login-email" class="text-subheadline text-muted-foreground md:text-sm">
        Email
      </label>
      <input
        id="login-email"
        data-slot="input"
        type="email"
        inputmode="email"
        autocapitalize="off"
        autocorrect="off"
        spellcheck={false}
        autocomplete="email webauthn"
        enterkeyhint="go"
        placeholder="you@example.com"
        bind:value={email}
        oninput={onEmailInput}
        onfocus={() => void startPasskeyAutofill()}
        aria-invalid={emailError ? 'true' : undefined}
        aria-describedby={emailError ? 'login-email-error' : undefined}
        class={INPUT_CLASS}
        required
      />
      {#if emailError}
        <p
          id="login-email-error"
          class="text-footnote text-destructive-text md:text-sm"
          role="alert"
        >
          {emailError}
        </p>
      {/if}
    </div>
    <PublicButton
      type="submit"
      variant={prominent ? 'default' : 'gray'}
      size="default"
      class={BIG}
      busy={isSending}
    >
      {#if isSending}
        <Loader2 class="size-5 animate-spin md:size-4" />
        Sending…
      {:else}
        <Mail class="size-5 md:size-4" />
        Send me a magic link
      {/if}
    </PublicButton>
  </form>
{/snippet}

{#snippet passwordForm(prominent: boolean)}
  <form onsubmit={handlePasswordLoginSubmit} class="flex flex-col gap-3.5" novalidate>
    <div class="flex flex-col gap-1.5">
      <label for="login-email" class="text-subheadline text-muted-foreground md:text-sm">
        Email
      </label>
      <input
        id="login-email"
        data-slot="input"
        type="email"
        inputmode="email"
        autocapitalize="off"
        autocorrect="off"
        spellcheck={false}
        autocomplete="email webauthn"
        enterkeyhint="next"
        placeholder="you@example.com"
        bind:value={email}
        oninput={onEmailInput}
        onfocus={() => void startPasskeyAutofill()}
        aria-invalid={emailError ? 'true' : undefined}
        aria-describedby={emailError ? 'login-email-error' : undefined}
        class={INPUT_CLASS}
        required
      />
      {#if emailError}
        <p
          id="login-email-error"
          class="text-footnote text-destructive-text md:text-sm"
          role="alert"
        >
          {emailError}
        </p>
      {/if}
    </div>
    <div class="flex flex-col gap-1.5">
      <label for="login-password" class="text-subheadline text-muted-foreground md:text-sm">
        Password
      </label>
      <div class="relative">
        <input
          id="login-password"
          data-slot="input"
          type={showPassword ? 'text' : 'password'}
          autocomplete="current-password"
          enterkeyhint="go"
          placeholder="Enter your password"
          bind:value={password}
          oninput={onPasswordInput}
          aria-invalid={passwordError ? 'true' : undefined}
          aria-describedby={passwordError ? 'login-password-error' : undefined}
          class="{INPUT_CLASS} pr-11 md:pr-10"
          required
        />
        <button
          type="button"
          onclick={() => (showPassword = !showPassword)}
          aria-label={showPassword ? 'Hide password' : 'Show password'}
          class="text-muted-foreground hover:text-foreground focus-visible:ring-ring absolute inset-y-0 right-0 flex items-center px-3 focus-visible:ring-2 focus-visible:outline-hidden"
        >
          {#if showPassword}
            <EyeOff class="size-5 md:size-4" aria-hidden="true" />
          {:else}
            <Eye class="size-5 md:size-4" aria-hidden="true" />
          {/if}
        </button>
      </div>
      {#if passwordError}
        <p
          id="login-password-error"
          class="text-footnote text-destructive-text md:text-sm"
          role="alert"
        >
          {passwordError}
        </p>
      {/if}
    </div>
    <div class="pt-0.5">
      <PublicButton
        type="submit"
        variant={prominent ? 'default' : 'gray'}
        size="default"
        class={BIG}
        busy={isSubmittingPassword}
      >
        {#if isSubmittingPassword}
          <Loader2 class="size-5 animate-spin md:size-4" />
          Signing in…
        {:else}
          <Lock class="size-5 md:size-4" />
          Sign in
        {/if}
      </PublicButton>
    </div>
  </form>
{/snippet}

{#snippet methodSwitcherForm(prominent: boolean)}
  <div class="flex flex-col gap-4">
    <SegmentedControl
      items={LOGIN_METHOD_ITEMS}
      value={loginMethod}
      onValueChange={handleLoginMethodChange}
      label="Sign-in method"
      role="tablist"
      idPrefix="login-method"
    />
    <div {...tabpanelProps('login-method', loginMethod)}>
      {#if loginMethod === 'password'}
        {@render passwordForm(prominent)}
      {:else}
        {@render emailForm(prominent)}
      {/if}
    </div>
  </div>
{/snippet}

{#snippet setupForm()}
  <form
    bind:this={setupFormEl}
    onsubmit={handleSetupSubmit}
    class="flex flex-col gap-3.5"
    novalidate
  >
    <div class="flex flex-col gap-1.5">
      <label for="setup-email" class="text-subheadline text-muted-foreground md:text-sm">
        Email
      </label>
      <input
        id="setup-email"
        data-slot="input"
        type="email"
        inputmode="email"
        autocapitalize="off"
        autocorrect="off"
        spellcheck={false}
        autocomplete="email"
        enterkeyhint="next"
        placeholder="owner@musichoarder.local"
        bind:value={email}
        oninput={onEmailInput}
        aria-invalid={emailError ? 'true' : undefined}
        aria-describedby={emailError ? 'setup-email-error' : undefined}
        class={INPUT_CLASS}
        required
      />
      {#if emailError}
        <p
          id="setup-email-error"
          class="text-footnote text-destructive-text md:text-sm"
          role="alert"
        >
          {emailError}
        </p>
      {/if}
    </div>

    <div class="flex flex-col gap-1.5">
      <label for="setup-display-name" class="text-subheadline text-muted-foreground md:text-sm">
        Display name (optional)
      </label>
      <input
        id="setup-display-name"
        data-slot="input"
        type="text"
        autocomplete="name"
        enterkeyhint="next"
        maxlength={100}
        placeholder="Admin"
        bind:value={displayName}
        class={INPUT_CLASS}
      />
    </div>

    <div class="flex flex-col gap-1.5">
      <label for="setup-password" class="text-subheadline text-muted-foreground md:text-sm">
        Password
      </label>
      <div class="relative">
        <input
          id="setup-password"
          data-slot="input"
          type={showPassword ? 'text' : 'password'}
          autocomplete="new-password"
          enterkeyhint="go"
          minlength={MIN_PASSWORD_LENGTH}
          bind:value={password}
          oninput={onPasswordInput}
          aria-invalid={passwordError ? 'true' : undefined}
          aria-describedby={passwordError
            ? 'setup-password-error setup-password-hint'
            : 'setup-password-hint'}
          class="{INPUT_CLASS} pr-11 md:pr-10"
          required
        />
        <button
          type="button"
          onclick={() => (showPassword = !showPassword)}
          aria-label={showPassword ? 'Hide password' : 'Show password'}
          class="text-muted-foreground hover:text-foreground focus-visible:ring-ring absolute inset-y-0 right-0 flex items-center px-3 focus-visible:ring-2 focus-visible:outline-hidden"
        >
          {#if showPassword}
            <EyeOff class="size-5 md:size-4" aria-hidden="true" />
          {:else}
            <Eye class="size-5 md:size-4" aria-hidden="true" />
          {/if}
        </button>
      </div>
      {#if passwordError}
        <p
          id="setup-password-error"
          class="text-footnote text-destructive-text md:text-sm"
          role="alert"
        >
          {passwordError}
        </p>
      {/if}
      <p id="setup-password-hint" class="text-footnote text-muted-foreground md:text-xs">
        Use at least {MIN_PASSWORD_LENGTH} characters.
      </p>
    </div>

    <div class="pt-1">
      <PublicButton
        type="submit"
        variant="default"
        size="default"
        class={BIG}
        busy={isCreatingAdmin}
      >
        {#if isCreatingAdmin}
          <Loader2 class="size-5 animate-spin md:size-4" />
          Creating account…
        {:else}
          <Lock class="size-5 md:size-4" />
          Create admin account
        {/if}
      </PublicButton>
    </div>
  </form>
{/snippet}

<!-- One tree at every width: a full-bleed phone screen, a centred card from md. (The page used
     to be two trees with different titles and copy; every change had to be made twice.) -->
<main
  class="bg-background text-foreground flex min-h-dvh flex-col md:items-center md:justify-center md:p-6"
>
  <div
    class="md:border-border md:bg-card flex w-full flex-1 flex-col px-6 pt-[calc(2.5rem+env(safe-area-inset-top))] pb-[calc(2rem+env(safe-area-inset-bottom))] md:max-w-md md:flex-none md:rounded-2xl md:border md:p-8 md:shadow-sm"
  >
    {#if data.switching}
      <!-- Cancel leads, where iOS puts a modal's way out. -->
      <div class="-mx-3 -mt-7 mb-3 flex md:-mx-2 md:-mt-4 md:mb-2">
        <PublicButton
          variant="ghost"
          size="default"
          class="text-primary hover:text-primary aria-expanded:text-primary text-body h-auto min-h-11 rounded-full px-3 py-2 font-normal md:min-h-9 md:px-2 md:py-1.5 md:text-sm"
          onclick={cancelSwitch}
        >
          Cancel
        </PublicButton>
      </div>
    {/if}
    <BrandMark class="size-12 md:size-10" />
    <h1 class="text-title-1 mt-6 md:mt-5 md:text-2xl md:font-semibold">
      {isSetupMode ? 'Create admin account' : data.switching ? 'Add an account' : 'Sign in'}
    </h1>
    <!-- Static, so it cannot reflow after hydration. -->
    <p class="text-callout text-muted-foreground mt-1.5 md:text-sm">
      {#if isSetupMode}
        Set up your local MusicHoarder owner account to sign in from any browser without an email
        server.
      {:else if passwordEnabled}
        Sign in to your MusicHoarder library with an emailed link, your password{data.inApp
          ? ''
          : ', or a passkey'}.
      {:else}
        Sign in to your MusicHoarder library with an emailed link{data.inApp ? '' : ' or a passkey'} —
        there are no passwords.
      {/if}
    </p>

    {#if data.switching && data.currentUser}
      <div
        class="bg-muted text-subheadline mt-5 flex items-start gap-2.5 rounded-xl px-4 py-3 md:text-sm"
      >
        <UserPlus class="text-muted-foreground mt-0.5 size-4 shrink-0" aria-hidden="true" />
        <span>
          You stay signed in as
          <span class="font-semibold">
            {data.currentUser.displayName ?? data.currentUser.email}
          </span> — the account you sign in with here becomes the active one, and you can switch back
          any time.
        </span>
      </div>
    {/if}

    <div class="mt-7 flex flex-col gap-4 md:mt-6 {waiting}">
      {#if isSetupMode}
        {@render setupForm()}
      {:else if passkeyFirst}
        {@render passkeyButton(true)}
        <p class="text-footnote text-muted-foreground text-center">
          {#if passwordEnabled}
            Email links open in Safari, not in this app — sign in here with a passkey or your
            password. You can manage both under Settings → Account.
          {:else}
            Email links open in Safari, not in this app — sign in here with a passkey. You can add
            one in Safari under Settings → Account.
          {/if}
        </p>
        {@render divider()}
        {#if passwordEnabled}
          {@render methodSwitcherForm(false)}
        {:else}
          {@render emailForm(false)}
        {/if}
      {:else if passwordEnabled}
        {@render methodSwitcherForm(true)}
        {#if inIosHomeScreenApp}
          <p class="text-footnote text-muted-foreground text-center">
            Passwords work inside this app, while emailed links open in Safari.
          </p>
        {/if}
      {:else}
        {@render emailForm(true)}
        {#if inIosHomeScreenApp}
          <p class="text-footnote text-muted-foreground text-center">
            Email links open in Safari, not in this app.
          </p>
        {/if}
      {/if}
    </div>

    {#if result?.ok}
      <div class="mt-5 flex items-start gap-2.5" role="status">
        <CircleCheck class="text-primary mt-0.5 size-5 shrink-0 md:size-4" aria-hidden="true" />
        <div class="min-w-0 flex-1">
          {#if result.magicLinkInLogs && !result.magicLinkUrl}
            <p class="text-headline md:text-sm md:font-semibold">
              Your sign-in link is in the server logs.
            </p>
            <p class="text-subheadline text-muted-foreground mt-1 md:text-xs">
              This server has no email service configured, so links are never emailed. If
              <span class="text-foreground break-words">{email}</span> matches a known account, the link
              was just written to the API logs. Find it with:
            </p>
            <code
              class="bg-muted text-footnote mt-2.5 block rounded-lg px-3 py-2.5 font-mono break-words select-all md:text-xs"
            >
              docker compose logs api | grep -i magic
            </code>
            <p class="text-subheadline text-muted-foreground mt-2 md:text-xs">
              Open the printed URL in this browser. It expires in 15 minutes.
            </p>
          {:else}
            <p class="text-headline md:text-sm md:font-semibold">Check your email.</p>
            <p class="text-subheadline text-muted-foreground mt-1 md:text-xs">
              If <span class="text-foreground break-words">{email}</span> matches a known account, a sign-in
              link is on its way. It expires in 15 minutes.
            </p>
            {#if result.magicLinkUrl}
              <div class="bg-muted mt-2.5 rounded-lg px-3 py-2.5">
                <p class="text-footnote text-muted-foreground md:text-xs">
                  Dev mode — link not emailed:
                </p>
                <a
                  href={result.magicLinkUrl}
                  class="text-subheadline text-primary mt-1 inline-flex items-center py-1 underline-offset-2 hover:underline md:text-sm pointer-coarse:min-h-11"
                >
                  Sign in with this link
                </a>
              </div>
            {/if}
          {/if}
        </div>
      </div>
    {:else if result && !result.ok}
      <p
        bind:this={resultAlertEl}
        tabindex="-1"
        class="text-subheadline text-destructive-text mt-5 flex items-start gap-2.5 outline-hidden md:text-sm"
        role="alert"
      >
        <CircleAlert class="mt-0.5 size-5 shrink-0 md:size-4" aria-hidden="true" />
        <span>{result.message}</span>
      </p>
    {/if}

    <div class="mt-7 flex flex-col gap-4 md:mt-6 {waiting}">
      {@render divider()}
      {#if !isSetupMode}
        <!-- Held (invisible) until support is known: nearly every browser has passkeys, so the
             demo button below does not jump down when this one arrives. -->
        {#if !passkeyFirst && (passkeySupported || !ready)}
          <div class="flex flex-col {ready ? '' : 'invisible'}">
            {@render passkeyButton(false)}
          </div>
        {/if}
        <PublicButton href="/auth/quick-connect" variant="gray" size="default" class={BIG}>
          <KeyRound class="size-5 md:size-4" aria-hidden="true" />
          Sign in with Quick Connect
        </PublicButton>
      {/if}

      <div class="flex flex-col gap-2">
        <PublicButton
          type="button"
          variant="gray"
          size="default"
          class={BIG}
          onclick={handleTryDemo}
          busy={isStartingDemo}
        >
          {#if isStartingDemo}
            <Loader2 class="size-5 animate-spin md:size-4" />
            Starting…
          {:else if isSetupMode}
            <Sparkles class="size-5 md:size-4" />
            Try the demo
          {:else}
            <Play class="size-5 md:size-4" />
            Try the demo
          {/if}
        </PublicButton>
        <p class="text-footnote text-muted-foreground text-center md:text-xs">
          {isSetupMode
            ? 'The demo account is read-only and shares a seeded library.'
            : 'The demo account is read-only and uses a sample library.'}
        </p>
      </div>
    </div>
  </div>
</main>
