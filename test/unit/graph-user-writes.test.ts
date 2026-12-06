import { describe, expect, it } from 'vitest';
import { canWriteUsers, DELEGATED_WRITE_SCOPES } from '../../src/graph/auth.js';

describe('canWriteUsers (Q-A: app-only + scoped)', () => {
  it('allows an app-only token (no oid)', () => {
    expect(canWriteUsers({})).toBe(true);
    expect(canWriteUsers({ oid: '' })).toBe(true);
  });

  it('allows a delegated token carrying a write scope', () => {
    for (const scope of DELEGATED_WRITE_SCOPES) {
      expect(canWriteUsers({ oid: 'u1', scp: `openid ${scope}` })).toBe(true);
    }
  });

  it('rejects a delegated token without a write scope', () => {
    expect(canWriteUsers({ oid: 'u1' })).toBe(false);
    expect(canWriteUsers({ oid: 'u1', scp: '' })).toBe(false);
    expect(canWriteUsers({ oid: 'u1', scp: 'User.Read openid profile' })).toBe(false);
    expect(canWriteUsers({ oid: 'u1', scp: 'User.ReadWrite' })).toBe(false);
  });
});
