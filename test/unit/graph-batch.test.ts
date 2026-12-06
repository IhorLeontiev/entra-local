import type { FastifyRequest } from 'fastify';
import { describe, expect, it } from 'vitest';
import { graphErrorBody, GraphMessages } from '../../src/graph/errors.js';

function fakeRequest(headers: Record<string, string | string[] | undefined> = {}): FastifyRequest {
  return { headers } as unknown as FastifyRequest;
}

describe('graphErrorBody', () => {
  it('carries code, message and innerError with date and request ids', () => {
    const body = graphErrorBody(fakeRequest(), 'Request_BadRequest', 'nope');
    expect(body.error.code).toBe('Request_BadRequest');
    expect(body.error.message).toBe('nope');
    const inner = body.error.innerError;
    expect(inner.date).toMatch(/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}$/);
    expect(inner['request-id']).toMatch(/^[0-9a-f-]{36}$/);
    // Without a client header the client id equals the request id.
    expect(inner['client-request-id']).toBe(inner['request-id']);
  });

  it('echoes a client-request-id header and issues a fresh request-id each time', () => {
    const id = '5f1e0a52-7a0c-4b0c-9a55-1d2e3f4a5b6c';
    const a = graphErrorBody(fakeRequest({ 'client-request-id': id }), 'X', 'm');
    const b = graphErrorBody(fakeRequest({ 'client-request-id': id }), 'X', 'm');
    expect(a.error.innerError['client-request-id']).toBe(id);
    expect(a.error.innerError['request-id']).not.toBe(b.error.innerError['request-id']);
  });
});

describe('GraphMessages (strings Graph consumers compare)', () => {
  it('keeps the conflict prefix and the complexity message exact', () => {
    for (const p of ['userPrincipalName', 'identities', 'proxyAddresses'] as const) {
      expect(
        GraphMessages.conflict(p).startsWith('Another object with the same value for property'),
      ).toBe(true);
    }
    expect(GraphMessages.passwordComplexity).toBe(
      'The specified password does not comply with password complexity requirements. Please provide a different password.',
    );
  });
});
