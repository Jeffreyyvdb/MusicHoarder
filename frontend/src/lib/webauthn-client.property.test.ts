import * as fc from 'fast-check';
import { describe, expect, it, vi } from 'vitest';
import { isPasskeySupported } from './webauthn-client.ts';

const capacitor = fc.option(
  fc.record(
    {
      isNativePlatform: fc.constantFrom(true, false).map((native) => () => native),
      getPlatform: fc.constantFrom('ios', 'android', 'web').map((p) => () => p)
    },
    { requiredKeys: [] }
  ),
  { nil: undefined }
);

describe('passkey support (9cc71b45)', () => {
  it('is never offered inside the app shell, and in a browser exactly when it has WebAuthn', async () => {
    await fc.assert(
      fc.property(
        capacitor,
        fc.boolean(),
        fc.boolean(),
        (cap, hasCredentialType, hasCredentials) => {
          vi.stubGlobal('window', {
            ...(hasCredentialType ? { PublicKeyCredential: class {} } : {}),
            ...(cap ? { Capacitor: cap } : {})
          });
          vi.stubGlobal('navigator', hasCredentials ? { credentials: {} } : {});
          const inShell = cap?.isNativePlatform?.() === true;
          expect(isPasskeySupported()).toBe(!inShell && hasCredentialType && hasCredentials);
        }
      )
    );
  });
});
