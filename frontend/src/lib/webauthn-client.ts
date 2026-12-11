// WebAuthn (passkey) browser helpers. The API speaks fido2-net-lib's JSON shape, which encodes
// every binary field as base64url and matches the standard WebAuthn camelCase contract. These
// helpers convert that shape to/from the `ArrayBuffer`s the `navigator.credentials` API needs.

import { isNativeShell } from './native/shell.ts';

/**
 * Whether this page can sign in with, or enrol, a passkey. Never inside the app shell (mobile/):
 * a web view gets a site's passkeys only when the app vouches for the site — on iOS by listing
 * its domain in the Associated Domains entitlement at build time, which a store app cannot do for
 * servers people host themselves — and WebKit there answers every request with NotAllowedError.
 * Offering the button would only produce that error.
 */
export function isPasskeySupported(): boolean {
  return (
    !isNativeShell() &&
    typeof window !== 'undefined' &&
    typeof window.PublicKeyCredential !== 'undefined' &&
    typeof navigator !== 'undefined' &&
    !!navigator.credentials
  );
}

function base64urlToBuffer(value: string): ArrayBuffer {
  const padded = value.replace(/-/g, '+').replace(/_/g, '/');
  const base64 = padded + '=='.slice(0, (4 - (padded.length % 4)) % 4);
  const binary = atob(base64);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
  return bytes.buffer;
}

function bufferToBase64url(buffer: ArrayBuffer): string {
  const bytes = new Uint8Array(buffer);
  let binary = '';
  for (let i = 0; i < bytes.length; i++) binary += String.fromCharCode(bytes[i]);
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

interface ServerDescriptor {
  type: PublicKeyCredentialType;
  id: string;
  transports?: AuthenticatorTransport[];
}

/** Maps fido2-net-lib's creation-options JSON into a `PublicKeyCredentialCreationOptions`. */
function toCreationOptions(json: Record<string, unknown>): PublicKeyCredentialCreationOptions {
  const user = json.user as { id: string; name: string; displayName: string };
  const exclude = (json.excludeCredentials as ServerDescriptor[] | undefined) ?? [];
  return {
    ...(json as object),
    challenge: base64urlToBuffer(json.challenge as string),
    user: { ...user, id: base64urlToBuffer(user.id) },
    excludeCredentials: exclude.map((c) => ({
      type: c.type,
      id: base64urlToBuffer(c.id),
      transports: c.transports
    }))
  } as PublicKeyCredentialCreationOptions;
}

/** Maps fido2-net-lib's request-options JSON into a `PublicKeyCredentialRequestOptions`. */
function toRequestOptions(json: Record<string, unknown>): PublicKeyCredentialRequestOptions {
  const allow = (json.allowCredentials as ServerDescriptor[] | undefined) ?? [];
  return {
    ...(json as object),
    challenge: base64urlToBuffer(json.challenge as string),
    allowCredentials: allow.map((c) => ({
      type: c.type,
      id: base64urlToBuffer(c.id),
      transports: c.transports
    }))
  } as PublicKeyCredentialRequestOptions;
}

/** Serializes a registration credential into the JSON shape the API expects. */
function attestationToJson(credential: PublicKeyCredential) {
  const response = credential.response as AuthenticatorAttestationResponse;
  const transports =
    typeof response.getTransports === 'function' ? response.getTransports() : undefined;
  return {
    id: credential.id,
    rawId: bufferToBase64url(credential.rawId),
    type: credential.type,
    clientExtensionResults: credential.getClientExtensionResults(),
    response: {
      attestationObject: bufferToBase64url(response.attestationObject),
      clientDataJSON: bufferToBase64url(response.clientDataJSON),
      transports
    }
  };
}

/** Serializes an authentication assertion into the JSON shape the API expects. */
function assertionToJson(credential: PublicKeyCredential) {
  const response = credential.response as AuthenticatorAssertionResponse;
  return {
    id: credential.id,
    rawId: bufferToBase64url(credential.rawId),
    type: credential.type,
    clientExtensionResults: credential.getClientExtensionResults(),
    response: {
      authenticatorData: bufferToBase64url(response.authenticatorData),
      clientDataJSON: bufferToBase64url(response.clientDataJSON),
      signature: bufferToBase64url(response.signature),
      userHandle: response.userHandle ? bufferToBase64url(response.userHandle) : null
    }
  };
}

/**
 * The parts of `PublicKeyCredential` that are newer than every browser this app supports, typed
 * here and feature-detected at each call.
 */
type ModernPublicKeyCredential = typeof PublicKeyCredential & {
  parseCreationOptionsFromJSON?: (json: unknown) => PublicKeyCredentialCreationOptions;
  parseRequestOptionsFromJSON?: (json: unknown) => PublicKeyCredentialRequestOptions;
  getClientCapabilities?: () => Promise<Record<string, boolean | undefined>>;
  signalUnknownCredential?: (options: { rpId: string; credentialId: string }) => Promise<void>;
  signalAllAcceptedCredentials?: (options: {
    rpId: string;
    userId: string;
    allAcceptedCredentialIds: string[];
  }) => Promise<void>;
  signalCurrentUserDetails?: (options: {
    rpId: string;
    userId: string;
    name: string;
    displayName: string;
  }) => Promise<void>;
};

const modern = () => window.PublicKeyCredential as ModernPublicKeyCredential;

/** The browser's own JSON parser when it has one (it also knows newer fields), else ours. */
function creationOptions(json: Record<string, unknown>): PublicKeyCredentialCreationOptions {
  const parse = modern().parseCreationOptionsFromJSON;
  if (parse) {
    try {
      return parse.call(PublicKeyCredential, json);
    } catch {
      // A shape the native parser rejects still works through ours.
    }
  }
  return toCreationOptions(json);
}

function requestOptions(json: Record<string, unknown>): PublicKeyCredentialRequestOptions {
  const parse = modern().parseRequestOptionsFromJSON;
  if (parse) {
    try {
      return parse.call(PublicKeyCredential, json);
    } catch {
      // As above.
    }
  }
  return toRequestOptions(json);
}

/**
 * True when the browser can offer passkeys in a field's autofill suggestions (conditional
 * mediation): the field then needs `webauthn` in its autocomplete tokens.
 */
export async function isPasskeyAutofillSupported(): Promise<boolean> {
  if (!isPasskeySupported()) return false;
  const pkc = modern();
  try {
    if (pkc.getClientCapabilities) {
      const capabilities = await pkc.getClientCapabilities.call(PublicKeyCredential);
      if (typeof capabilities.conditionalGet === 'boolean') return capabilities.conditionalGet;
    }
    return (await PublicKeyCredential.isConditionalMediationAvailable?.()) === true;
  } catch {
    return false;
  }
}

/** Runs the registration ceremony from server options; returns the API-bound attestation JSON. */
export async function createPasskey(options: Record<string, unknown>) {
  const credential = (await navigator.credentials.create({
    publicKey: creationOptions(options)
  })) as PublicKeyCredential | null;
  if (!credential) throw new Error('Passkey creation was cancelled.');
  return attestationToJson(credential);
}

export type AssertionMode = {
  /** 'conditional' waits for the person to pick a passkey from a field's autofill. */
  mediation?: CredentialMediationRequirement;
  signal?: AbortSignal;
};

/** Runs the authentication ceremony from server options; returns the API-bound assertion JSON. */
export async function getPasskeyAssertion(
  options: Record<string, unknown>,
  mode: AssertionMode = {}
) {
  const credential = (await navigator.credentials.get({
    publicKey: requestOptions(options),
    ...(mode.mediation ? { mediation: mode.mediation } : {}),
    ...(mode.signal ? { signal: mode.signal } : {})
  })) as PublicKeyCredential | null;
  if (!credential) throw new Error('Passkey sign-in was cancelled.');
  return assertionToJson(credential);
}

// WebAuthn Signal API: tells the password manager what the server knows, so it stops offering a
// passkey that was removed here and shows the account's current name. Every call is a hint — it is
// skipped where unsupported, and a failure is never shown to the person.
//
// Which passkeys may be signalled is the server's call: it never reports a passkey as unknown, nor
// sends the full list, for the user ids every instance shares (the frozen owner and demo ids),
// because two instances behind one RP id (a database rebuilt behind the same host) can each hold
// passkeys for those users.

export async function signalUnknownPasskey(rpId: string, credentialId: string): Promise<void> {
  const signal = isPasskeySupported() ? modern().signalUnknownCredential : undefined;
  if (!signal || !rpId || !credentialId) return;
  try {
    await signal.call(PublicKeyCredential, { rpId, credentialId });
  } catch (err) {
    console.warn('signalUnknownCredential failed', err);
  }
}

export type PasskeySignalInfo = {
  rpId: string;
  userId: string;
  name: string;
  displayName: string;
  /** Null when the server cannot know all of this user's passkeys: then no full list is sent. */
  credentialIds: string[] | null;
};

export async function signalAccountPasskeys(info: PasskeySignalInfo): Promise<void> {
  if (!isPasskeySupported() || !info.rpId) return;
  const pkc = modern();
  try {
    if (info.credentialIds) {
      await pkc.signalAllAcceptedCredentials?.call(PublicKeyCredential, {
        rpId: info.rpId,
        userId: info.userId,
        allAcceptedCredentialIds: info.credentialIds
      });
    }
    await pkc.signalCurrentUserDetails?.call(PublicKeyCredential, {
      rpId: info.rpId,
      userId: info.userId,
      name: info.name,
      displayName: info.displayName
    });
  } catch (err) {
    console.warn('passkey signal failed', err);
  }
}
