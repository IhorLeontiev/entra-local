import { randomBytes } from 'node:crypto';
import { describe, expect, it } from 'vitest';
import { createSealedStateCodec } from '../../src/identity/authState.js';
import {
  createCodeDelivery,
  primaryLanguageTag,
  type CodeDeliveryRequest,
  type CodeSender,
} from '../../src/identity/codeDelivery.js';
import { generateCode } from '../../src/identity/selfService.js';

/** Unit tests for the native-authentication building blocks (spec 2026-12-05_36). */

describe('createSealedStateCodec', () => {
  interface Snap {
    a: number;
    b: string;
  }
  const snap: Snap = { a: 1, b: 'two' };

  it('round-trips a snapshot', () => {
    const codec = createSealedStateCodec<Snap>();
    expect(codec.open(codec.seal(snap))).toEqual(snap);
  });

  it('seals the same snapshot to different tokens', () => {
    const codec = createSealedStateCodec<Snap>();
    expect(codec.seal(snap)).not.toBe(codec.seal(snap));
  });

  it('rejects a flipped byte, another key, another aad, truncation and garbage', () => {
    const key = randomBytes(32);
    const codec = createSealedStateCodec<Snap>(key);
    const token = codec.seal(snap);
    const raw = Buffer.from(token, 'base64url');
    for (const index of [0, 12, 28, raw.length - 1]) {
      const tampered = Buffer.from(raw);
      tampered[index] = tampered[index]! ^ 0x01;
      expect(codec.open(tampered.toString('base64url'))).toBeUndefined();
    }
    expect(createSealedStateCodec<Snap>(randomBytes(32)).open(token)).toBeUndefined();
    expect(createSealedStateCodec<Snap>(key, 'other-aad').open(token)).toBeUndefined();
    expect(codec.open(raw.subarray(0, 28).toString('base64url'))).toBeUndefined();
    expect(codec.open(raw.subarray(0, raw.length - 3).toString('base64url'))).toBeUndefined();
    expect(codec.open('')).toBeUndefined();
    expect(codec.open('not a token!')).toBeUndefined();
  });

  it('rejects a sealed value that is not a JSON object', () => {
    const codec = createSealedStateCodec<unknown>();
    expect(codec.open(codec.seal(42))).toBeUndefined();
    expect(codec.open(codec.seal('text'))).toBeUndefined();
    expect(codec.open(codec.seal(null))).toBeUndefined();
    expect(codec.open(codec.seal([1]))).toBeUndefined();
  });
});

describe('generateCode', () => {
  it('defaults to 6 digits and honours a length', () => {
    for (let i = 0; i < 50; i++) {
      expect(generateCode()).toMatch(/^\d{6}$/);
      expect(generateCode(8)).toMatch(/^\d{8}$/);
    }
  });
});

describe('createCodeDelivery', () => {
  const req = (over: Partial<CodeDeliveryRequest> = {}): CodeDeliveryRequest => ({
    requestType: 'signIn',
    channel: 'email',
    to: 'alice@contoso.com',
    code: '12345678',
    clientId: 'client-1',
    surface: 'native',
    ...over,
  });

  it('records delivered codes newest first and filters by recipient case-insensitively', async () => {
    const logs: string[] = [];
    let t = 0;
    const delivery = createCodeDelivery({ log: (m) => logs.push(m), now: () => (t += 1000) });
    await delivery.deliverCode(req({ code: '00000001' }));
    await delivery.deliverCode(req({ to: 'bob@contoso.com', code: '00000002' }));
    await delivery.deliverCode(req({ to: 'Alice@Contoso.com', code: '00000003' }));

    expect(delivery.outbox().map((e) => e.code)).toEqual(['00000003', '00000002', '00000001']);
    expect(delivery.outbox({ to: 'ALICE@contoso.com' }).map((e) => e.code)).toEqual([
      '00000003',
      '00000001',
    ]);
    expect(delivery.outbox({ to: 'alice' })).toEqual([]);
    const [newest] = delivery.outbox();
    expect(Object.keys(newest!).sort()).toEqual([
      'channel',
      'clientId',
      'code',
      'createdAt',
      'id',
      'requestType',
      'surface',
      'to',
    ]);
    expect(newest!.createdAt).toBe(new Date(3000).toISOString());
  });

  it('logs the simulated e-mail line', async () => {
    const logs: string[] = [];
    const delivery = createCodeDelivery({ log: (m) => logs.push(m) });
    await delivery.deliverCode(req());
    expect(logs).toEqual([
      '[simulated e-mail] verification code for alice@contoso.com: 12345678 (signIn, client client-1)',
    ]);
  });

  it('keeps the last 100 entries and drops the oldest', async () => {
    const delivery = createCodeDelivery({ log: () => undefined });
    for (let i = 0; i < 105; i++) {
      await delivery.deliverCode(req({ code: String(i).padStart(8, '0') }));
    }
    const all = delivery.outbox();
    expect(all).toHaveLength(100);
    expect(all[0]!.code).toBe('00000104');
    expect(all[99]!.code).toBe('00000005');
  });

  it('returns the failure and records and logs nothing when the sender fails', async () => {
    const logs: string[] = [];
    const sender: CodeSender = {
      send: () => Promise.resolve({ delivered: false, reason: 'smtp down' }),
    };
    const delivery = createCodeDelivery({ log: (m) => logs.push(m), sender });
    await expect(delivery.deliverCode(req())).resolves.toEqual({
      delivered: false,
      reason: 'smtp down',
    });
    expect(delivery.outbox()).toEqual([]);
    expect(logs).toEqual([]);
  });
});

describe('primaryLanguageTag', () => {
  it('returns the first tag without quality', () => {
    expect(primaryLanguageTag('fr-FR,fr;q=0.9,en;q=0.8')).toBe('fr-FR');
    expect(primaryLanguageTag('en')).toBe('en');
    expect(primaryLanguageTag(['de-DE', 'en'])).toBe('de-DE');
  });

  it('returns undefined for a missing, empty or wildcard header', () => {
    expect(primaryLanguageTag(undefined)).toBeUndefined();
    expect(primaryLanguageTag('')).toBeUndefined();
    expect(primaryLanguageTag('*')).toBeUndefined();
  });
});
