import type { FastifyReply, FastifyRequest } from 'fastify';
import type { User, UserIdentity } from '../../store/types.js';
import { correlationId, type GrantHandler } from '../token.js';
import { field, type Body } from '../clientAuth.js';
import { primaryLanguageTag } from '../codeDelivery.js';
import { resolveResource, scopesAreValid, splitScopes } from '../scopes.js';
import { generateCode } from '../selfService.js';
import { resolveNativeClient, type NativeAuthContext } from './context.js';
import {
  codeMatches,
  hashNativeCode,
  type ContinuationState,
  type SignInStep,
} from './continuationToken.js';
import {
  codeSendFailed,
  expiredContinuation,
  invalidContinuation,
  invalidOob,
  invalidScope,
  missingParam,
  missingRedirect,
  sendNativeError,
  userDisabled,
  userGone,
  userNotFound,
  wrongPassword,
  wrongStep,
  type NativeErrorPreset,
} from './errors.js';

/**
 * Native-authentication sign-in: `/initiate` (resolve the account, pick the method), `/challenge`
 * (start the method: nothing for a password, send a code for oob; calling it again is a resend) and
 * the `password` / `oob` grants on `/token`. The account decides the method; the client's
 * `challenge_type` list only gates what it may be offered.
 */

// provisional: replace from golden fixtures
export const NATIVE_CODE_LENGTH = 8;
// provisional: replace from golden fixtures
export const RESEND_INTERVAL_SECONDS = 300;

export type ChallengeType = 'password' | 'oob' | 'redirect';

const KNOWN_CHALLENGE_TYPES: readonly string[] = ['password', 'oob', 'redirect'];

/** The challenge types a client offers (whitespace separated); unknown values are ignored. */
export function parseChallengeTypes(raw: string): Set<string> {
  return new Set(raw.split(/\s+/).filter((t) => KNOWN_CHALLENGE_TYPES.includes(t)));
}

/** Where a one-time code is sent: `mail`, else an e-mail sign-in identity, else a UPN with `@`. */
export function deliveryAddress(user: User, identities: UserIdentity[]): string | null {
  if (user.mail) return user.mail;
  const identity = identities.find((i) => i.signInType === 'emailAddress' && i.issuerAssignedId);
  if (identity) return identity.issuerAssignedId;
  return user.userPrincipalName.includes('@') ? user.userPrincipalName : null;
}

/**
 * The account decides: a user with a password gets `password`, a user without one gets `oob` (needs
 * a delivery address). Either falls back to `redirect` when the client did not offer the method.
 */
export function chooseSignInMethod(
  user: User,
  address: string | null,
  offered: Set<string>,
): ChallengeType {
  if (user.hasPassword) return offered.has('password') ? 'password' : 'redirect';
  return offered.has('oob') && address !== null ? 'oob' : 'redirect';
}

/** `alice@contoso.com` → `a***e@contoso.com`; a local part of up to 2 characters → `a***@…`. */
// provisional: replace from golden fixtures (the domain is kept)
export function maskEmailLabel(email: string): string {
  const at = email.lastIndexOf('@');
  const local = at === -1 ? email : email.slice(0, at);
  const domain = at === -1 ? '' : email.slice(at);
  const masked =
    local.length <= 2 ? `${local.slice(0, 1)}***` : `${local[0]}***${local[local.length - 1]}`;
  return `${masked}${domain}`;
}

function fail(request: FastifyRequest, reply: FastifyReply, preset: NativeErrorPreset): void {
  sendNativeError(reply, preset, correlationId(request));
}

function sendJson(reply: FastifyReply, body: unknown): void {
  void reply
    .code(200)
    .header('cache-control', 'no-store')
    .header('pragma', 'no-cache')
    .type('application/json')
    .send(body);
}

function bodyOf(request: FastifyRequest): Body {
  return (request.body ?? {}) as Body;
}

/**
 * The request's `challenge_type` list, or send the matching error: the list is required and must
 * include `redirect`.
 */
function readOfferedChallengeTypes(
  request: FastifyRequest,
  reply: FastifyReply,
  body: Body,
): Set<string> | undefined {
  const challengeTypes = field(body, 'challenge_type');
  if (!challengeTypes) {
    fail(request, reply, missingParam('challenge_type'));
    return undefined;
  }
  const offered = parseChallengeTypes(challengeTypes);
  if (!offered.has('redirect')) {
    fail(request, reply, missingRedirect());
    return undefined;
  }
  return offered;
}

/** The user an `/initiate` request names: sign-in name (UPN or identity), then e-mail. */
function findUser(ctx: NativeAuthContext, name: string): User | undefined {
  return ctx.store.users.findBySignInName(name) ?? ctx.store.users.findByEmail(name);
}

export async function handleInitiate(
  ctx: NativeAuthContext,
  request: FastifyRequest,
  reply: FastifyReply,
): Promise<void> {
  const body = bodyOf(request);
  const client = resolveNativeClient(ctx.store, ctx.config, body);
  if ('failure' in client) return fail(request, reply, client.failure);

  const offered = readOfferedChallengeTypes(request, reply, body);
  if (!offered) return;

  const username = field(body, 'username');
  if (!username) return fail(request, reply, missingParam('username'));

  // A disabled account is let through here and rejected at `/token`.
  const user = findUser(ctx, username.trim());
  if (!user) return fail(request, reply, userNotFound());

  const address = deliveryAddress(user, ctx.store.users.listIdentities(user.id));
  if (chooseSignInMethod(user, address, offered) === 'redirect') {
    return sendJson(reply, { challenge_type: 'redirect' });
  }
  sendJson(reply, {
    continuation_token: ctx.tokens.issue({
      flow: 'signin',
      step: 'initiated',
      clientId: client.app.appId,
      userId: user.id,
    }),
  });
}

/** Open the request's continuation token for `clientId`, or send the matching error. */
function openToken(
  ctx: NativeAuthContext,
  request: FastifyRequest,
  reply: FastifyReply,
  body: Body,
  clientId: string,
): ContinuationState | undefined {
  const token = field(body, 'continuation_token');
  if (!token) {
    fail(request, reply, missingParam('continuation_token'));
    return undefined;
  }
  const opened = ctx.tokens.open(token, clientId);
  if (!opened.ok) {
    fail(
      request,
      reply,
      opened.reason === 'expired' ? expiredContinuation() : invalidContinuation(),
    );
    return undefined;
  }
  return opened.state;
}

export async function handleChallenge(
  ctx: NativeAuthContext,
  request: FastifyRequest,
  reply: FastifyReply,
): Promise<void> {
  const body = bodyOf(request);
  const client = resolveNativeClient(ctx.store, ctx.config, body);
  if ('failure' in client) return fail(request, reply, client.failure);

  const offered = readOfferedChallengeTypes(request, reply, body);
  if (!offered) return;

  // Any sign-in step is accepted, so calling `/challenge` again with the newest token is a resend.
  const clientId = client.app.appId;
  const state = openToken(ctx, request, reply, body, clientId);
  if (!state) return;

  const user = ctx.store.users.getById(state.userId);
  if (!user) return fail(request, reply, userGone());

  const address = deliveryAddress(user, ctx.store.users.listIdentities(user.id));
  const method = chooseSignInMethod(user, address, offered);

  if (method === 'password') {
    return sendJson(reply, {
      challenge_type: 'password',
      continuation_token: ctx.tokens.issue({
        flow: 'signin',
        step: 'password',
        clientId,
        userId: user.id,
      }),
    });
  }
  if (method === 'redirect' || address === null) {
    return sendJson(reply, { challenge_type: 'redirect' });
  }

  const code = generateCode(NATIVE_CODE_LENGTH);
  const locale = primaryLanguageTag(request.headers['accept-language']);
  const delivery = await ctx.codeDelivery.deliverCode({
    requestType: 'signIn',
    channel: 'email',
    to: address,
    code,
    clientId,
    surface: 'native',
    ...(locale !== undefined ? { locale } : {}),
    correlationId: correlationId(request),
  });
  if (!delivery.delivered) return fail(request, reply, codeSendFailed());

  sendJson(reply, {
    continuation_token: ctx.tokens.issue({
      flow: 'signin',
      step: 'oob',
      clientId,
      userId: user.id,
      codeHash: hashNativeCode(user.id, code),
    }),
    challenge_type: 'oob',
    binding_method: 'prompt',
    challenge_target_label: maskEmailLabel(address),
    challenge_channel: 'email',
    code_length: NATIVE_CODE_LENGTH,
    interval: RESEND_INTERVAL_SECONDS,
  });
}

/**
 * The shared body of the `password` and `oob` grants. `check` validates the credential against the
 * opened token's user and returns the error to send when it fails.
 */
function credentialGrant(
  ctx: NativeAuthContext,
  step: SignInStep,
  credentialField: string,
  check: (user: User, state: ContinuationState, credential: string) => NativeErrorPreset | null,
): GrantHandler {
  return async (request, reply, _tokenCtx, body) => {
    const client = resolveNativeClient(ctx.store, ctx.config, body);
    if ('failure' in client) return fail(request, reply, client.failure);
    const app = client.app;

    const state = openToken(ctx, request, reply, body, app.appId);
    if (!state) return;
    if (state.step !== step) return fail(request, reply, wrongStep());

    const credential = field(body, credentialField);
    if (!credential) return fail(request, reply, missingParam(credentialField));

    const scopes = splitScopes(field(body, 'scope') ?? '');
    if (scopes.length === 0 || !scopesAreValid(scopes, ctx.store, ctx.config)) {
      return fail(request, reply, invalidScope());
    }

    const user = ctx.store.users.getById(state.userId);
    if (!user) return fail(request, reply, userGone());

    // The credential is checked before the account state, so a wrong credential never reveals
    // whether the account is disabled.
    const problem = check(user, state, credential);
    if (problem) return fail(request, reply, problem);
    if (!user.accountEnabled) return fail(request, reply, userDisabled());

    const tokenResponse = await ctx.tokenService.buildTokenResponse({
      app,
      user,
      scopes,
      resource: resolveResource(scopes),
      nonce: null,
      grant: 'native',
      ipAddress: request.ip,
      authTime: Math.floor(ctx.now() / 1000),
    });
    tokenResponse.scope = scopes.join(' ');
    sendJson(reply, tokenResponse);
  };
}

export function passwordGrant(ctx: NativeAuthContext): GrantHandler {
  return credentialGrant(ctx, 'password', 'password', (user, _state, password) =>
    ctx.store.users.verifyPassword(user.id, password) ? null : wrongPassword(),
  );
}

export function oobGrant(ctx: NativeAuthContext): GrantHandler {
  return credentialGrant(ctx, 'oob', 'oob', (_user, state, oob) =>
    codeMatches(state, oob) ? null : invalidOob(),
  );
}
