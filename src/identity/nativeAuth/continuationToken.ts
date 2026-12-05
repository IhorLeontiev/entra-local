import { createHash, randomBytes, timingSafeEqual } from 'node:crypto';
import { createSealedStateCodec } from '../authState.js';

/**
 * Native-authentication continuation tokens: stateless, AES-GCM sealed snapshots of one sign-in
 * attempt (`{ flow, step, clientId, userId, codeHash?, exp }`). Nothing is stored server-side, so a
 * token stays valid (and replayable) until it expires, which is what lets a client retry the same
 * token after a wrong password or code. A token is bound to the client it was issued to, and every
 * issued token gets a fresh lifetime. Tokens do not survive an emulator restart (per-process key).
 */

/** Lifetime of every issued continuation token. */
export const CONTINUATION_TTL_MS = 15 * 60_000;

export type NativeFlow = 'signin';

const SIGN_IN_STEPS = ['initiated', 'password', 'oob'] as const;
export type SignInStep = (typeof SIGN_IN_STEPS)[number];

export interface ContinuationState {
  v: 1;
  flow: NativeFlow;
  step: SignInStep;
  clientId: string;
  userId: string;
  /** `step: 'oob'` only: {@link hashNativeCode} of the code that was sent. */
  codeHash?: string;
  /** Epoch ms after which the token is rejected. */
  exp: number;
}

export type OpenResult =
  | { ok: true; state: ContinuationState }
  | { ok: false; reason: 'invalid' | 'expired' };

export interface ContinuationTokens {
  issue(p: Omit<ContinuationState, 'v' | 'exp'>): string;
  /** Unseal `token` and check it was issued to `clientId` and is unexpired. */
  open(token: string, clientId: string): OpenResult;
}

export function createContinuationTokens(
  opts: { key?: Buffer; now?: () => number } = {},
): ContinuationTokens {
  const now = opts.now ?? ((): number => Date.now());
  const codec = createSealedStateCodec<ContinuationState>(
    opts.key ?? randomBytes(32),
    'entra-local/native-auth/continuation/v1',
  );
  return {
    issue(p) {
      return codec.seal({ v: 1, ...p, exp: now() + CONTINUATION_TTL_MS });
    },
    open(token, clientId) {
      const state = codec.open(token);
      if (
        !state ||
        state.v !== 1 ||
        state.flow !== 'signin' ||
        !SIGN_IN_STEPS.includes(state.step) ||
        typeof state.userId !== 'string' ||
        typeof state.exp !== 'number' ||
        state.clientId !== clientId
      ) {
        return { ok: false, reason: 'invalid' };
      }
      if (now() > state.exp) return { ok: false, reason: 'expired' };
      return { ok: true, state };
    },
  };
}

/** SHA-256 (hex) binding a one-time code to the sign-in flow and the user it was sent to. */
export function hashNativeCode(userId: string, code: string): string {
  return createHash('sha256').update(`signin\n${userId}\n${code}`, 'utf8').digest('hex');
}

/** Whether `submitted` (trimmed) is the code recorded in `state`; constant-time comparison. */
export function codeMatches(state: ContinuationState, submitted: string): boolean {
  if (state.codeHash === undefined) return false;
  const expected = Buffer.from(state.codeHash, 'utf8');
  const actual = Buffer.from(hashNativeCode(state.userId, submitted.trim()), 'utf8');
  return expected.length === actual.length && timingSafeEqual(expected, actual);
}
