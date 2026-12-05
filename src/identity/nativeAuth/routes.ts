import type { FastifyInstance, FastifyReply, FastifyRequest } from 'fastify';
import { NATIVE_AUTH_ENDPOINTS, tenantRoute } from '../../http/pathmap.js';
import { tenantGuard } from '../../http/tenant.js';
import type { GrantHandler } from '../token.js';
import type { NativeAuthContext } from './context.js';
import { createContinuationTokens } from './continuationToken.js';
import { handleChallenge, handleInitiate, oobGrant, passwordGrant } from './signIn.js';

/**
 * Register the Entra External ID native-authentication routes (`POST /{tenant}/oauth2/v2.0/initiate`
 * and `/challenge`) and return the `/token` grants they add (`password`, `oob`) for
 * `registerTokenRoute`. Only called with `NATIVE_AUTH=true`.
 */
export function registerNativeAuth(app: FastifyInstance): Record<string, GrantHandler> {
  const ctx: NativeAuthContext = {
    store: app.store,
    config: app.config,
    tokenService: app.tokenService,
    codeDelivery: app.codeDelivery,
    tokens: createContinuationTokens(),
    now: () => Date.now(),
  };
  const guard = { preHandler: tenantGuard('oauth') };

  app.post(
    tenantRoute(NATIVE_AUTH_ENDPOINTS.initiate),
    guard,
    (request: FastifyRequest, reply: FastifyReply): Promise<void> =>
      handleInitiate(ctx, request, reply),
  );
  app.post(
    tenantRoute(NATIVE_AUTH_ENDPOINTS.challenge),
    guard,
    (request: FastifyRequest, reply: FastifyReply): Promise<void> =>
      handleChallenge(ctx, request, reply),
  );

  return { password: passwordGrant(ctx), oob: oobGrant(ctx) };
}
