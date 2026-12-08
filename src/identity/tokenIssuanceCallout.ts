import { randomUUID } from 'node:crypto';
import type { Config } from '../config/schema.js';
import { deterministicGuid } from '../config/directoryFile.js';
import type { Store } from '../store/store.js';
import type { AppRegistration, User } from '../store/types.js';
import { servicePrincipalObjectId } from '../tokens/claims.js';
import {
  createCustomExtensionCaller,
  customExtensionErrorDescription,
  describeCalloutTarget,
  failure,
  normalizeActionType,
  parseJsonAnswer,
  resolveCalloutAudience,
  type CalloutLog,
  type Failed,
} from './customExtension.js';

/**
 * The OnTokenIssuanceStart custom authentication extension callout (Entra "custom claims
 * provider"): while a delegated token is issued, the emulator posts the sign-in context to a REST
 * endpoint and adds the claims the endpoint returns to the ID token and the access token. A failed
 * call fails the token request. See `docs/token-issuance-callout.md`.
 *
 * Contract: https://learn.microsoft.com/en-us/entra/identity-platform/custom-claims-provider-reference
 * The generic caller (token, POST, timeout, retries, error codes, logging) is `customExtension.ts`.
 */

export const TOKEN_ISSUANCE_EVENT_TYPE = 'microsoft.graph.authenticationEvent.tokenIssuanceStart';
export const TOKEN_ISSUANCE_DATA_TYPE = 'microsoft.graph.onTokenIssuanceStartCalloutData';
export const PROVIDE_CLAIMS_ACTION = 'microsoft.graph.tokenIssuanceStart.provideClaimsForToken';

/** Maximum size of all claim keys and values together (Microsoft: 3 KB). */
export const MAX_CLAIMS_BYTES = 3 * 1024;

/**
 * Claims a claims provider can never set (they would break the token's identity or validation):
 * they are dropped, with a warning. Compared case-insensitively.
 */
export const PROTECTED_CLAIMS: readonly string[] = [
  'iss',
  'aud',
  'sub',
  'oid',
  'tid',
  'exp',
  'iat',
  'nbf',
  'ver',
  'azp',
  'azpacr',
  'appid',
  'scp',
  'roles',
  'nonce',
  'auth_time',
  'uti',
  'rh',
  'sid',
  'aio',
  'idtyp',
];
const PROTECTED = new Set(PROTECTED_CLAIMS);

const DEFAULT_LOCALE = 'en-us';
const DEFAULT_CLIENT_IP = '127.0.0.1';

/** A claim value Entra accepts from a claims provider: a string or an array of strings. */
export type ProvidedClaimValue = string | string[];
export type ProvidedClaims = Record<string, ProvidedClaimValue>;

interface ServicePrincipalRef {
  id: string;
  appId: string;
  appDisplayName: string;
  displayName: string;
}

export interface TokenIssuanceCalloutRequest {
  type: typeof TOKEN_ISSUANCE_EVENT_TYPE;
  source: string;
  data: {
    '@odata.type': typeof TOKEN_ISSUANCE_DATA_TYPE;
    tenantId: string;
    authenticationEventListenerId: string;
    customAuthenticationExtensionId: string;
    authenticationContext: {
      correlationId: string;
      client: { ip: string; locale: string; market: string };
      protocol: 'OAUTH2.0';
      clientServicePrincipal: ServicePrincipalRef;
      resourceServicePrincipal: ServicePrincipalRef;
      user: Record<string, string>;
    };
  };
}

export interface TokenIssuanceContext {
  tenantId: string;
  /** The client application (the `client_id`). */
  client: AppRegistration;
  /** The resource app (the access token audience): its registration, or only its identifier. */
  resource: { appId: string; registration?: AppRegistration | undefined };
  user: User;
  clientIp?: string | undefined;
  locale?: string | undefined;
  correlationId?: string | undefined;
}

function servicePrincipal(
  tenantId: string,
  appId: string,
  registration: AppRegistration | undefined,
): ServicePrincipalRef {
  const name = registration?.displayName ?? appId;
  return {
    id: servicePrincipalObjectId(tenantId, appId),
    appId,
    appDisplayName: name,
    displayName: name,
  };
}

/** `2016-03-01T15:23:40Z`: the format of the reference's `createdDateTime`. */
function isoSeconds(epochSeconds: number): string {
  return new Date(epochSeconds * 1000).toISOString().replace(/\.\d{3}Z$/, 'Z');
}

/** The reference's `user` object, with the fields the emulator knows (null fields are omitted). */
function userObject(user: User): Record<string, string> {
  const fields: Record<string, string | null> = {
    createdDateTime: isoSeconds(user.createdAt),
    displayName: user.displayName,
    givenName: user.givenName,
    id: user.id,
    mail: user.mail,
    surname: user.surname,
    userPrincipalName: user.userPrincipalName,
    userType: 'Member',
  };
  return Object.fromEntries(
    Object.entries(fields).filter((e): e is [string, string] => e[1] !== null),
  );
}

export function buildTokenIssuancePayload(ctx: TokenIssuanceContext): TokenIssuanceCalloutRequest {
  const { tenantId } = ctx;
  const locale = ctx.locale?.toLowerCase() ?? DEFAULT_LOCALE;
  return {
    type: TOKEN_ISSUANCE_EVENT_TYPE,
    source: `/tenants/${tenantId}/applications/${ctx.resource.appId}`,
    data: {
      '@odata.type': TOKEN_ISSUANCE_DATA_TYPE,
      tenantId,
      authenticationEventListenerId: deterministicGuid(`${tenantId}:onTokenIssuanceStart:listener`),
      customAuthenticationExtensionId: deterministicGuid(
        `${tenantId}:onTokenIssuanceStart:extension`,
      ),
      authenticationContext: {
        correlationId: ctx.correlationId ?? randomUUID(),
        client: { ip: ctx.clientIp ?? DEFAULT_CLIENT_IP, locale, market: locale },
        protocol: 'OAUTH2.0',
        clientServicePrincipal: servicePrincipal(tenantId, ctx.client.appId, ctx.client),
        resourceServicePrincipal: servicePrincipal(
          tenantId,
          ctx.resource.appId,
          ctx.resource.registration,
        ),
        user: userObject(ctx.user),
      },
    },
  };
}

/**
 * Judge the receiver's answer: success is exactly `200`, JSON, one `provideClaimsForToken` action
 * with a `claims` object whose values are strings or arrays of strings (the data types Microsoft
 * supports), keys not empty, together at most 3 KB. Retryable: 5xx only.
 */
export function interpretTokenIssuanceResponse(
  status: number,
  contentType: string | null,
  body: string,
): { ok: true; claims: ProvidedClaims } | Failed {
  const answer = parseJsonAnswer(status, contentType, body);
  if (!answer.ok) return answer;
  const actions = (answer.json as { data?: { actions?: unknown } } | null)?.data?.actions;
  if (!Array.isArray(actions) || actions.length !== 1) {
    return failure('invalidActionCount', false, '', body);
  }
  const action = actions[0] as Record<string, unknown> | null;
  if (normalizeActionType(action?.['@odata.type']) !== PROVIDE_CLAIMS_ACTION.toLowerCase()) {
    return failure('invalidActionType', false, '', body);
  }
  const claims = action?.claims;
  if (claims === undefined || claims === null) return failure('nullClaims', false, '', body);
  if (typeof claims !== 'object' || Array.isArray(claims)) {
    return failure('invalidBody', false, 'claims is not an object', body);
  }
  let size = 0;
  for (const [key, value] of Object.entries(claims)) {
    if (key.trim() === '') return failure('emptyClaimKey', false, '', body);
    const values = Array.isArray(value) ? value : [value];
    if (!values.every((v) => typeof v === 'string')) {
      return failure(
        'invalidBody',
        false,
        `claim '${key}' is not a string or a string array`,
        body,
      );
    }
    size +=
      Buffer.byteLength(key) +
      values.reduce((n: number, v) => n + Buffer.byteLength(v as string), 0);
  }
  if (size > MAX_CLAIMS_BYTES) {
    return failure('claimsSizeExceeded', false, `${size} bytes`, body);
  }
  return { ok: true, claims: claims as ProvidedClaims };
}

/**
 * Copy `provided` into a token's claim set, never overwriting a protected claim. Returns the names
 * that were dropped for being protected.
 */
export function applyProvidedClaims(
  target: Record<string, unknown>,
  provided: ProvidedClaims,
): string[] {
  const dropped: string[] = [];
  for (const [name, value] of Object.entries(provided)) {
    if (PROTECTED.has(name.toLowerCase())) {
      dropped.push(name);
      continue;
    }
    target[name] = value;
  }
  return dropped;
}

/** The token request failed because the callout did; the token endpoint answers with this. */
export class TokenIssuanceCalloutError extends Error {
  constructor(
    readonly errorCode: number,
    readonly extensionName: string,
  ) {
    super(`Token issuance callout failed: ${extensionName} (${errorCode})`);
    this.name = 'TokenIssuanceCalloutError';
  }

  /** The OAuth error text, shaped like the OTP callout's (`AADSTS1100001` with the inner code). */
  // provisional: replace from golden fixtures (error code, HTTP status and text)
  get description(): string {
    return customExtensionErrorDescription(this.errorCode);
  }
}

/** The one start-up line (and the warning for a resource that is not registered). */
export function announceTokenIssuanceCallout(
  callout: NonNullable<Config['tokenIssuanceCallout']>,
  store: Store,
  log: CalloutLog,
): void {
  log.info(
    `Token issuance callout enabled: ${describeCalloutTarget(callout.url)} ` +
      `(resource ${callout.resource}, timeout ${callout.timeoutMs} ms, retries ${callout.maxRetries}, ` +
      `apps ${callout.appIds.length > 0 ? callout.appIds.join(',') : 'all'})`,
  );
  if (resolveCalloutAudience(store, callout.resource) === undefined) {
    log.warn(
      `Token issuance callout resource '${callout.resource}' matches no registered application: ` +
        'no token can be issued until an app with that id or app id URI exists',
    );
  }
}

export interface TokenIssuanceCalloutDeps {
  config: Config;
  store: Store;
  mintToken: (audience: string) => Promise<string>;
  log: CalloutLog;
  /** Tests. */
  fetch?: typeof fetch;
  now?: () => number;
}

export interface TokenIssuanceCallout {
  /** Whether tokens issued to this client app go through the callout. */
  appliesTo(clientAppId: string): boolean;
  /** The claims the receiver provides; throws {@link TokenIssuanceCalloutError} on any failure. */
  provideClaims(ctx: TokenIssuanceContext): Promise<ProvidedClaims>;
}

export function createTokenIssuanceCallout(deps: TokenIssuanceCalloutDeps): TokenIssuanceCallout {
  const callout = deps.config.tokenIssuanceCallout;
  if (!callout) throw new Error('createTokenIssuanceCallout needs config.tokenIssuanceCallout');
  const apps = new Set(callout.appIds.map((id) => id.toLowerCase()));
  const caller = createCustomExtensionCaller({
    endpoint: callout,
    label: 'Token issuance callout',
    store: deps.store,
    mintToken: deps.mintToken,
    log: deps.log,
    ...(deps.fetch !== undefined ? { fetch: deps.fetch } : {}),
    ...(deps.now !== undefined ? { now: deps.now } : {}),
  });

  return {
    appliesTo: (clientAppId) => apps.size === 0 || apps.has(clientAppId.toLowerCase()),

    async provideClaims(ctx) {
      const result = await caller.call({
        buildPayload: () => buildTokenIssuancePayload(ctx),
        interpret: (status, contentType, body) => {
          const verdict = interpretTokenIssuanceResponse(status, contentType, body);
          return verdict.ok ? { ok: true, value: verdict.claims } : verdict;
        },
        describeSuccess: (ms) =>
          `Token issuance callout accepted the request for ${ctx.user.userPrincipalName} ` +
          `(client ${ctx.client.appId}, HTTP 200, ${ms} ms)`,
        describeOutcome: `no token was issued to ${ctx.user.userPrincipalName} (client ${ctx.client.appId})`,
      });
      if (!result.ok) throw new TokenIssuanceCalloutError(result.errorCode, result.name);
      return result.value;
    },
  };
}
