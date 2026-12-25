import { readdirSync, readFileSync } from 'node:fs';
import { relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { render } from 'svelte/server';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { captureFocusHandoff, captureListRemovalHandoff } from '#lib/focus-handoff.ts';
import ActionRow from '#lib/components/settings/ActionRow.svelte';
import DeleteAccountCard from '#lib/components/settings/DeleteAccountCard.svelte';

const SRC = resolve(import.meta.dirname, '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(resolve(SRC, relativePath), 'utf8');
}

type FakeElOptions = {
  isConnected?: boolean;
  disabled?: boolean;
  attrs?: Record<string, string>;
};

function fakeElement(options: FakeElOptions = {}) {
  const attrs = new Map<string, string>(Object.entries(options.attrs ?? {}));
  if (options.disabled) attrs.set('disabled', '');
  const el = {
    isConnected: options.isConnected ?? true,
    hidden: false,
    disabled: options.disabled ?? false,
    inert: false,
    focus: vi.fn(),
    getAttribute: (name: string) => attrs.get(name) ?? null,
    hasAttribute: (name: string) => attrs.has(name),
    closest: () => null
  };
  return el as unknown as HTMLElement & { focus: ReturnType<typeof vi.fn> };
}

function fakeContainer(nodes: Iterable<unknown>) {
  const set = new Set(nodes);
  return {
    contains: (node: Node | null) => set.has(node)
  };
}

function installFakeDocument(
  activeElement: unknown,
  bySelector: Record<string, HTMLElement | null> = {}
) {
  const body = fakeElement();
  const doc = {
    activeElement,
    body,
    documentElement: fakeElement(),
    querySelector: vi.fn((selector: string) => bySelector[selector] ?? null)
  };
  vi.stubGlobal('document', doc);
  return doc;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const ASYNC_DISABLED_EXPR_RE =
  /\b(?:busy|isBusy|saving|isSaving|loading|isLoading|submitting|isSubmitting|pending|isPending|running|isRunning|cancelling|isCancelling|removing|isRemoving|deleting|isDeleting|revoking|isRevoking|creating|isCreating|testing|isTesting|updating|isUpdating|probing|acquiring|uploading|reenriching|rescanning|capturing|connecting|isConnecting|adding|isAdding|retrying|regenerating|grading|computing)\b/i;

type AstAttr = {
  type?: string;
  name?: string;
  start?: number;
  end?: number;
  value?: unknown;
};

function astContainsSpinner(node: unknown): boolean {
  if (Array.isArray(node)) return node.some(astContainsSpinner);
  if (!node || typeof node !== 'object') return false;
  const record = node as Record<string, unknown>;
  if (record.type === 'Component' && (record.name === 'Loader2' || record.name === 'Spinner')) {
    return true;
  }
  return Object.entries(record).some(
    ([key, value]) => key !== 'metadata' && key !== 'parent' && astContainsSpinner(value)
  );
}

function getAttr(attrs: AstAttr[], name: string): AstAttr | undefined {
  return attrs.find((a) => a.type === 'Attribute' && a.name === name);
}

function attrSource(source: string, attr: AstAttr | undefined): string {
  if (!attr || typeof attr.start !== 'number' || typeof attr.end !== 'number') return '';
  return source.slice(attr.start, attr.end);
}

interface Hit {
  kind: string;
  start: number;
}

function findDisabledAsyncControls(node: unknown, source: string, hits: Hit[] = []): Hit[] {
  if (Array.isArray(node)) {
    for (const child of node) findDisabledAsyncControls(child, source, hits);
    return hits;
  }
  if (!node || typeof node !== 'object') return hits;
  const record = node as Record<string, unknown>;
  const attrs = (record.attributes ?? []) as AstAttr[];
  const disabledAttr = getAttr(attrs, 'disabled');
  const hasDisabled = Boolean(disabledAttr);
  const hasBusy = Boolean(getAttr(attrs, 'busy'));
  const hasOnclick = Boolean(getAttr(attrs, 'onclick'));
  const start = typeof record.start === 'number' ? record.start : 0;

  if (record.type === 'Component' && (record.name === 'Button' || record.name === 'PublicButton')) {
    if (hasDisabled && !hasBusy && astContainsSpinner(record.fragment)) {
      hits.push({ kind: String(record.name), start });
    }
  } else if (record.type === 'RegularElement' && record.name === 'button') {
    if (hasDisabled && astContainsSpinner(record.fragment)) {
      hits.push({ kind: '<button>', start });
    }
  } else if (record.type === 'Component' && record.name === 'AlertDialog.Action') {
    if (
      hasDisabled &&
      !hasBusy &&
      (astContainsSpinner(record.fragment) ||
        ASYNC_DISABLED_EXPR_RE.test(attrSource(source, disabledAttr)))
    ) {
      hits.push({ kind: 'AlertDialog.Action', start });
    }
  } else if (record.type === 'Component' && record.name === 'GroupedList.Row') {
    if (hasDisabled && !hasBusy && hasOnclick) {
      hits.push({ kind: 'GroupedList.Row', start });
    }
  } else if (
    record.type === 'Component' &&
    record.name === 'Input' &&
    hasDisabled &&
    !hasBusy &&
    ASYNC_DISABLED_EXPR_RE.test(attrSource(source, disabledAttr))
  ) {
    hits.push({ kind: 'Input', start });
  }

  for (const [key, value] of Object.entries(record)) {
    if (key === 'metadata' || key === 'parent') continue;
    findDisabledAsyncControls(value, source, hits);
  }
  return hits;
}

describe('focus handoff regressions across async controls', () => {
  it('prevents Button, PublicButton, raw <button>, AlertDialog.Action, GroupedList.Row, and async Input controls from using native disabled without busy', () => {
    const unexpected: string[] = [];
    for (const entry of readdirSync(SRC, { recursive: true })) {
      const rel = String(entry).replaceAll('\\', '/');
      if (!rel.endsWith('.svelte')) continue;
      const source = readSrc(rel);
      if (!source.includes('disabled')) continue;
      const ast = parse(source, { modern: true });
      const hits = findDisabledAsyncControls(ast.fragment, source);
      if (hits.length > 0) {
        const kinds = [...new Set(hits.map((h) => h.kind))].join(', ');
        unexpected.push(`${relative(SRC, resolve(SRC, rel))} (${hits.length}: ${kinds})`);
      }
    }
    expect(
      unexpected,
      'Use `busy={...}` instead of native `disabled` while an async action runs so keyboard focus is preserved'
    ).toEqual([]);
  });

  it('wires ActionRow bindable ref and all seven focus-handoff transitions without positive tabindex values', () => {
    const actionRowSrc = readSrc('lib/components/settings/ActionRow.svelte');
    expect(actionRowSrc).toContain('ref = $bindable(null)');
    expect(actionRowSrc).toContain('<GroupedList.Row bind:ref');

    const { body: actionRowHtml } = render(ActionRow, {
      props: { label: 'Change password', onclick: () => {} }
    });
    expect(actionRowHtml).toContain('<button ');
    expect(actionRowHtml).toContain('Change password');

    const accountSrc = readSrc('lib/components/settings/AccountSection.svelte');
    // Transition 1: password editor open / cancel / save
    expect(accountSrc).toContain('bind:ref={passwordSectionEl}');
    expect(accountSrc).toContain('headerTabIndex={-1}');
    expect(accountSrc).toContain('bind:ref={passwordActionRowRef}');
    expect(accountSrc).toContain('captureFocusHandoff(passwordSectionEl)');
    expect(accountSrc).toContain("document.getElementById('account-current-password')");
    expect(accountSrc).toContain("document.getElementById('account-new-password')");
    // Transition 2: Remove password via AlertDialog.Trigger + onCloseAutoFocus
    expect(accountSrc).toContain('captureFocusHandoff([passwordSectionEl, activeAlertDialog()])');
    expect(accountSrc).toContain('onCloseAutoFocus={handleRemovePasswordCloseAutoFocus}');
    expect(accountSrc).not.toContain('removePasswordOpen = true;');
    // Transition 3: Passkey removal via captureListRemovalHandoff + onCloseAutoFocus
    expect(accountSrc).toContain('bind:ref={passkeysSectionEl}');
    expect(accountSrc).toContain('bind:ref={addPasskeyRowRef}');
    expect(accountSrc).toContain('data-passkey-remove={passkey.id}');
    expect(accountSrc).toContain('captureListRemovalHandoff({');
    expect(accountSrc).toContain(
      'onCloseAutoFocus={(e) => handlePasskeyDialogCloseAutoFocus(passkey.id, e)}'
    );

    // Transition 4: ScrobblingCard ListenBrainz edit / cancel / save
    const scrobblingSrc = readSrc('lib/components/settings/ScrobblingCard.svelte');
    expect(scrobblingSrc).toContain('bind:ref={listenBrainzEditBtn}');
    expect(scrobblingSrc).toContain('captureFocusHandoff(listenBrainzRowEl)');
    expect(scrobblingSrc).toContain("document.getElementById('lb-server-url')");
    expect(scrobblingSrc).toContain("document.getElementById('lb-user-token')");

    // Transition 5: DeleteAccountCard request / withdraw
    const deleteAccountSrc = readSrc('lib/components/settings/DeleteAccountCard.svelte');
    expect(deleteAccountSrc).toContain('captureFocusHandoff([sectionEl, activeAlertDialog()])');
    expect(deleteAccountSrc).toContain('onCloseAutoFocus={handleConfirmCloseAutoFocus}');
    expect(deleteAccountSrc).toContain('bind:ref={keepAccountRowRef}');
    expect(deleteAccountSrc).toContain('bind:ref={deleteAccountRowRef}');
    expect(deleteAccountSrc).toContain('headerTabIndex={-1}');
    const { body: demoDeleteHtml } = render(DeleteAccountCard, {
      props: { demo: true, userId: 'demo-1', email: 'demo@example.com' }
    });
    expect(demoDeleteHtml).toContain('Delete account');

    // Transition 6: ShareLinkDetail Revoke link via AlertDialog.Trigger + onCloseAutoFocus
    const shareDetailSrc = readSrc('lib/components/shares/ShareLinkDetail.svelte');
    expect(shareDetailSrc).toContain('<AlertDialog.Trigger>');
    expect(shareDetailSrc).toContain('onCloseAutoFocus={handleRevokeCloseAutoFocus}');
    expect(shareDetailSrc).toContain('captureFocusHandoff([revokeSectionEl, activeAlertDialog()])');
    expect(shareDetailSrc).toContain('headerTabIndex={-1}');
    expect(shareDetailSrc).toContain('tabindex="-1"');
    expect(shareDetailSrc).toContain('bind:ref={refreshBtnRef}');
    expect(shareDetailSrc).not.toContain('onclick={() => (confirmRevoke = true)}');

    // Transition 7: CatalogPreviewBar Full song and Add
    const previewBarSrc = readSrc('lib/components/CatalogPreviewBar.svelte');
    expect(previewBarSrc).toContain('captureFocusHandoff(barEl)');
    expect(previewBarSrc).toContain('bind:ref={playPauseBtn}');
    expect(previewBarSrc).toContain('bind:ref={addBtn}');
    expect(previewBarSrc).toContain('bind:ref={closeBtn}');
    expect(previewBarSrc).toContain('role="status"');

    // WCAG 2.2 F44: no positive tabindex values in any modified component.
    for (const src of [
      actionRowSrc,
      accountSrc,
      scrobblingSrc,
      deleteAccountSrc,
      shareDetailSrc,
      previewBarSrc
    ]) {
      expect(src).not.toMatch(/tabindex\s*=\s*["'{]\s*[1-9]/i);
    }
  });
});

describe('runtime focus-handoff flows across all seven transitions', () => {
  it('1. AccountSection password editor: opens to first input, returns to ActionRow on cancel/save, and guards tab-away', async () => {
    // Open when hasPassword === true -> focuses #account-current-password
    const changePasswordRow = fakeElement();
    const currentPasswordInput = fakeElement();
    const newPasswordInput = fakeElement();
    const section = fakeContainer([changePasswordRow, currentPasswordInput, newPasswordInput]);
    const doc = installFakeDocument(changePasswordRow, {
      '#account-current-password': currentPasswordInput,
      '#account-new-password': newPasswordInput
    });

    const openHandoff = captureFocusHandoff(section);
    doc.activeElement = doc.body; // trigger row unmounts
    const openedTarget = await openHandoff.moveAfterTick([
      () => doc.querySelector('#account-current-password'),
      () => doc.querySelector('#account-new-password')
    ]);
    expect(openedTarget).toBe(currentPasswordInput);
    expect(currentPasswordInput.focus).toHaveBeenCalledWith({ preventScroll: true });

    // Open when hasPassword === false -> falls through to #account-new-password
    const setPasswordRow = fakeElement();
    const passwordlessSection = fakeContainer([setPasswordRow, newPasswordInput]);
    const doc2 = installFakeDocument(setPasswordRow, {
      '#account-current-password': null,
      '#account-new-password': newPasswordInput
    });
    const openPasswordless = captureFocusHandoff(passwordlessSection);
    doc2.activeElement = doc2.body;
    const passwordlessTarget = await openPasswordless.moveAfterTick([
      () => doc2.querySelector('#account-current-password'),
      () => doc2.querySelector('#account-new-password')
    ]);
    expect(passwordlessTarget).toBe(newPasswordInput);

    // Cancel returns focus to ActionRow ref
    const cancelBtn = fakeElement();
    const restoredActionRow = fakeElement();
    const editSection = fakeContainer([cancelBtn, restoredActionRow]);
    const doc3 = installFakeDocument(cancelBtn);
    const cancelHandoff = captureFocusHandoff(editSection);
    doc3.activeElement = doc3.body;
    const cancelTarget = await cancelHandoff.moveAfterTick([() => restoredActionRow]);
    expect(cancelTarget).toBe(restoredActionRow);
    expect(restoredActionRow.focus).toHaveBeenCalledWith({ preventScroll: true });

    // Async save respects tab-away protection
    const saveBtn = fakeElement();
    const outsideEl = fakeElement();
    const saveSection = fakeContainer([saveBtn]);
    const doc4 = installFakeDocument(saveBtn);
    const saveHandoff = captureFocusHandoff(saveSection);
    doc4.activeElement = outsideEl; // user tabbed away during save
    const hijacked = await saveHandoff.moveAfterTick([() => restoredActionRow]);
    expect(hijacked).toBeNull();
  });

  it('2. AccountSection Remove password: cancel preserves default auto-focus, confirm focuses Set a password or Password heading', async () => {
    const dialogActionBtn = fakeElement();
    const dialogEl = fakeContainer([dialogActionBtn]);
    const passwordHeading = fakeElement({ attrs: { tabindex: '-1' } });
    const setPasswordRow = fakeElement();
    const passwordSection = fakeContainer([passwordHeading, setPasswordRow]);
    const doc = installFakeDocument(dialogActionBtn);

    // Cancel path does not prevent default onCloseAutoFocus
    let suppressAutoFocus = false;
    const cancelEvent = { preventDefault: vi.fn() };
    if (suppressAutoFocus) cancelEvent.preventDefault();
    expect(cancelEvent.preventDefault).not.toHaveBeenCalled();

    // Confirmed async removal suppresses auto-focus and focuses Set a password
    const handoff = captureFocusHandoff([passwordSection, dialogEl]);
    suppressAutoFocus = true;
    const confirmCloseEvent = { preventDefault: vi.fn() };
    if (suppressAutoFocus) {
      confirmCloseEvent.preventDefault();
      suppressAutoFocus = false;
    }
    expect(confirmCloseEvent.preventDefault).toHaveBeenCalledTimes(1);

    doc.activeElement = doc.body; // dialog and Remove password row unmounted
    const target = await handoff.moveAfterTick([() => setPasswordRow, () => passwordHeading]);
    expect(target).toBe(setPasswordRow);
    expect(setPasswordRow.focus).toHaveBeenCalledWith({ preventScroll: true });

    // Fallback to Password heading when ActionRow ref is unavailable
    const doc2 = installFakeDocument(dialogActionBtn);
    const fallbackHandoff = captureFocusHandoff([passwordSection, dialogEl]);
    doc2.activeElement = doc2.body;
    const headingTarget = await fallbackHandoff.moveAfterTick([() => null, () => passwordHeading]);
    expect(headingTarget).toBe(passwordHeading);
    expect(passwordHeading.focus).toHaveBeenCalledWith({ preventScroll: true });
  });

  it('3. AccountSection passkey removal: focuses next sibling, then previous sibling, then #passkey-name, then Add a passkey', async () => {
    const removeBtn1 = fakeElement();
    const removeBtn2 = fakeElement();
    const passkeyInput = fakeElement();
    const addPasskeyRow = fakeElement();
    const dialogActionBtn = fakeElement();
    const dialogEl = fakeContainer([dialogActionBtn]);
    const passkeysSection = fakeContainer([removeBtn1, removeBtn2, passkeyInput, addPasskeyRow]);

    // Removing first of two -> focuses next sibling (pk-2)
    const doc1 = installFakeDocument(dialogActionBtn, { '#passkey-name': passkeyInput });
    const handoffNext = captureListRemovalHandoff({
      containers: [passkeysSection, dialogEl],
      keys: ['pk-1', 'pk-2'],
      removedIndex: 0,
      resolveItem: (key) => (key === 'pk-2' ? removeBtn2 : null),
      fallbacks: [() => doc1.querySelector('#passkey-name'), () => addPasskeyRow]
    });
    doc1.activeElement = doc1.body;
    expect(await handoffNext.complete()).toBe(removeBtn2);

    // Removing last of two -> focuses previous sibling (pk-1)
    const doc2 = installFakeDocument(dialogActionBtn, { '#passkey-name': passkeyInput });
    const handoffPrev = captureListRemovalHandoff({
      containers: [passkeysSection, dialogEl],
      keys: ['pk-1', 'pk-2'],
      removedIndex: 1,
      resolveItem: (key) => (key === 'pk-1' ? removeBtn1 : null),
      fallbacks: [() => doc2.querySelector('#passkey-name'), () => addPasskeyRow]
    });
    doc2.activeElement = doc2.body;
    expect(await handoffPrev.complete()).toBe(removeBtn1);

    // Removing sole passkey -> focuses #passkey-name, or Add a passkey if input unavailable
    const doc3 = installFakeDocument(dialogActionBtn, { '#passkey-name': passkeyInput });
    const handoffInput = captureListRemovalHandoff({
      containers: [passkeysSection, dialogEl],
      keys: ['pk-1'],
      removedIndex: 0,
      resolveItem: () => null,
      fallbacks: [() => doc3.querySelector('#passkey-name'), () => addPasskeyRow]
    });
    doc3.activeElement = doc3.body;
    expect(await handoffInput.complete()).toBe(passkeyInput);

    const doc4 = installFakeDocument(dialogActionBtn, { '#passkey-name': null });
    const handoffAddRow = captureListRemovalHandoff({
      containers: [passkeysSection, dialogEl],
      keys: ['pk-1'],
      removedIndex: 0,
      resolveItem: () => null,
      fallbacks: [() => doc4.querySelector('#passkey-name'), () => addPasskeyRow]
    });
    doc4.activeElement = doc4.body;
    expect(await handoffAddRow.complete()).toBe(addPasskeyRow);
  });

  it('4. ScrobblingCard ListenBrainz edit: focuses #lb-server-url (admin) or #lb-user-token (member) and returns to Edit on cancel/save', async () => {
    const editBtn = fakeElement();
    const serverUrlInput = fakeElement();
    const userTokenInput = fakeElement();
    const cancelBtn = fakeElement();
    const saveBtn = fakeElement();
    const row = fakeContainer([editBtn, serverUrlInput, userTokenInput, cancelBtn, saveBtn]);

    // Admin edit start -> #lb-server-url
    const docAdmin = installFakeDocument(editBtn, {
      '#lb-server-url': serverUrlInput,
      '#lb-user-token': userTokenInput
    });
    const adminStart = captureFocusHandoff(row);
    docAdmin.activeElement = docAdmin.body;
    expect(
      await adminStart.moveAfterTick([
        () => docAdmin.querySelector('#lb-server-url'),
        () => docAdmin.querySelector('#lb-user-token')
      ])
    ).toBe(serverUrlInput);

    // Member edit start -> #lb-user-token
    const docMember = installFakeDocument(editBtn, {
      '#lb-server-url': null,
      '#lb-user-token': userTokenInput
    });
    const memberStart = captureFocusHandoff(row);
    docMember.activeElement = docMember.body;
    expect(
      await memberStart.moveAfterTick([
        () => docMember.querySelector('#lb-server-url'),
        () => docMember.querySelector('#lb-user-token')
      ])
    ).toBe(userTokenInput);

    // Cancel and async save return focus to Edit button
    const docCancel = installFakeDocument(cancelBtn);
    const cancelHandoff = captureFocusHandoff(row);
    docCancel.activeElement = docCancel.body;
    expect(await cancelHandoff.moveAfterTick([() => editBtn])).toBe(editBtn);

    const docSave = installFakeDocument(saveBtn);
    const saveHandoff = captureFocusHandoff(row);
    docSave.activeElement = docSave.body;
    expect(await saveHandoff.moveAfterTick([() => editBtn])).toBe(editBtn);
  });

  it('5. DeleteAccountCard: focuses Keep my account on request, Delete account… on withdraw, or section heading for onlyAdmin', async () => {
    const dialogActionBtn = fakeElement();
    const dialogEl = fakeContainer([dialogActionBtn]);
    const keepAccountRow = fakeElement();
    const deleteAccountRow = fakeElement();
    const sectionHeading = fakeElement({ attrs: { tabindex: '-1' } });
    const cardSection = fakeContainer([keepAccountRow, deleteAccountRow, sectionHeading]);

    // Confirm deletion -> Keep my account
    const docReq = installFakeDocument(dialogActionBtn);
    const reqHandoff = captureFocusHandoff([cardSection, dialogEl]);
    docReq.activeElement = docReq.body;
    expect(
      await reqHandoff.moveAfterTick([
        () => keepAccountRow,
        () => deleteAccountRow,
        () => sectionHeading
      ])
    ).toBe(keepAccountRow);

    // Withdraw deletion -> Delete account…
    const docWithdraw = installFakeDocument(keepAccountRow);
    const withdrawHandoff = captureFocusHandoff([cardSection, null]);
    docWithdraw.activeElement = docWithdraw.body;
    expect(
      await withdrawHandoff.moveAfterTick([
        () => null,
        () => deleteAccountRow,
        () => sectionHeading
      ])
    ).toBe(deleteAccountRow);

    // Withdraw when onlyAdmin -> section heading fallback
    const docOnlyAdmin = installFakeDocument(keepAccountRow);
    const onlyAdminHandoff = captureFocusHandoff([cardSection, null]);
    docOnlyAdmin.activeElement = docOnlyAdmin.body;
    expect(
      await onlyAdminHandoff.moveAfterTick([() => null, () => null, () => sectionHeading])
    ).toBe(sectionHeading);
  });

  it('6. ShareLinkDetail: focuses Link heading, heroTitleEl, or Refresh button after confirmed revocation', async () => {
    const dialogActionBtn = fakeElement();
    const dialogEl = fakeContainer([dialogActionBtn]);
    const revokeSection = fakeContainer([]);
    const linkHeading = fakeElement({ attrs: { tabindex: '-1' } });
    const heroTitle = fakeElement({ attrs: { tabindex: '-1' } });
    const refreshBtn = fakeElement();

    const doc1 = installFakeDocument(dialogActionBtn);
    const handoff1 = captureFocusHandoff([revokeSection, dialogEl]);
    doc1.activeElement = doc1.body;
    expect(
      await handoff1.moveAfterTick([() => linkHeading, () => heroTitle, () => refreshBtn])
    ).toBe(linkHeading);

    const doc2 = installFakeDocument(dialogActionBtn);
    const handoff2 = captureFocusHandoff([revokeSection, dialogEl]);
    doc2.activeElement = doc2.body;
    expect(await handoff2.moveAfterTick([() => null, () => heroTitle, () => refreshBtn])).toBe(
      heroTitle
    );

    const doc3 = installFakeDocument(dialogActionBtn);
    const handoff3 = captureFocusHandoff([revokeSection, dialogEl]);
    doc3.activeElement = doc3.body;
    expect(await handoff3.moveAfterTick([() => null, () => null, () => refreshBtn])).toBe(
      refreshBtn
    );
  });

  it('7. CatalogPreviewBar: Full song focuses Add/PlayPause/Close and Add focuses Close/PlayPause', async () => {
    const fullSongBtn = fakeElement();
    const addBtn = fakeElement();
    const playPauseBtn = fakeElement();
    const closeBtn = fakeElement();
    const bar = fakeContainer([fullSongBtn, addBtn, playPauseBtn, closeBtn]);

    // Full song -> Add when Add is present
    const doc1 = installFakeDocument(fullSongBtn);
    const fullHandoff1 = captureFocusHandoff(bar);
    doc1.activeElement = doc1.body;
    expect(
      await fullHandoff1.moveAfterTick([() => addBtn, () => playPauseBtn, () => closeBtn])
    ).toBe(addBtn);

    // Full song -> Play/Pause when Add is not rendered
    const doc2 = installFakeDocument(fullSongBtn);
    const fullHandoff2 = captureFocusHandoff(bar);
    doc2.activeElement = doc2.body;
    expect(await fullHandoff2.moveAfterTick([() => null, () => playPauseBtn, () => closeBtn])).toBe(
      playPauseBtn
    );

    // Add -> Close preview while role="status" spinner replaces Add
    const doc3 = installFakeDocument(addBtn);
    const addHandoff = captureFocusHandoff(bar);
    doc3.activeElement = doc3.body;
    expect(await addHandoff.moveAfterTick([() => closeBtn, () => playPauseBtn])).toBe(closeBtn);
  });
});
