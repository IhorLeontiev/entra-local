import { randomUUID } from 'node:crypto';
import { deterministicGuid } from '../config/directoryFile.js';
import { GUID_RE, type Config } from '../config/schema.js';
import type { Store } from '../store/store.js';
import type { AppRegistration } from '../store/types.js';
import { servicePrincipalObjectId } from '../tokens/claims.js';
import type {
  CodeDeliveryRequest,
  CodeDeliveryResult,
  CodeSender,
  OtpRequestType,
} from './codeDelivery.js';

/**
 * The OnOtpSend custom authentication extension callout: a {@link CodeSender} that posts every
 * e-mail one-time code to a REST endpoint the way Entra External ID does, and reports a failed call
 * as an undelivered code (so no code is issued). See `docs/otp-send-callout.md`.
 *
 * The token, the `Authorization` header and the URL query are never logged.
 */

export const OTP_SEND_EVENT_TYPE = 'microsoft.graph.authenticationEvent.emailOtpSend';
export const OTP_SEND_DATA_TYPE = 'microsoft.graph.onOtpSendCalloutData';
export const CONTINUE_ACTION = 'microsoft.graph.OtpSend.continueWithDefaultBehavior';

/** Fallback `client.locale`/`client.market` when the request has no `Accept-Language`. */
const DEFAULT_LOCALE = 'en-us';
const DEFAULT_CLIENT_IP = '127.0.0.1';
/** How much of a failing answer's body is logged. */
const BODY_EXCERPT_LENGTH = 200;
/** Query parameter values shorter than this are not scrubbed individually (they would mangle the log). */
const MIN_SECRET_LENGTH = 4;

interface ServicePrincipalRef {
  id: string;
  appId: string;
  appDisplayName: string;
  displayName: string;
}

export interface OtpSendCalloutRequest {
  type: typeof OTP_SEND_EVENT_TYPE;
  source: string;
  data: {
    '@odata.type': typeof OTP_SEND_DATA_TYPE;
    otpContext: { identifier: string; oneTimeCode: string };
    tenantId: string;
    authenticationEventListenerId: string;
    customAuthenticationExtensionId: string;
    authenticationContext: {
      correlationId: string;
      client: { ip: string; locale: string; market: string };
      protocol: 'OAUTH2.0';
      requestType: OtpRequestType;
      clientServicePrincipal: ServicePrincipalRef;
      resourceServicePrincipal: ServicePrincipalRef;
    };
  };
}

/** Entra's custom-extension error code (troubleshooting guide) plus a stable name for the logs. */
export interface CalloutFailure {
  errorCode: number;
  name: string;
  retryable: boolean;
  detail: string;
  /** The receiver's body for status and body problems, uncut: scrubbed before it is cut for a log. */
  body?: string;
}

type Failed = { ok: false } & CalloutFailure;

const FAILURES = {
  unexpected: { errorCode: 1003001, name: 'CustomExtensionUnexpectedError' },
  invalidStatus: { errorCode: 1003002, name: 'CustomExtensionInvalidHTTPStatus' },
  invalidBody: { errorCode: 1003003, name: 'CustomExtensionInvalidResponseBody' },
  timedOut: { errorCode: 1003005, name: 'CustomExtensionTimedOut' },
  invalidContentType: { errorCode: 1003006, name: 'CustomExtensionInvalidResponseContentType' },
  emptyResponse: { errorCode: 1003009, name: 'CustomExtensionEmptyResponse' },
  invalidActionCount: { errorCode: 1003010, name: 'CustomExtensionInvalidNumberOfActions' },
  invalidActionType: { errorCode: 1003012, name: 'CustomExtensionInvalidActionType' },
  resourceNotFound: {
    errorCode: 1003016,
    name: 'CustomExtensionResourceServicePrincipalNotFound',
  },
  connection: { errorCode: 1003027, name: 'CustomExtensionConnectionError' },
} as const;

function failure(
  kind: keyof typeof FAILURES,
  retryable: boolean,
  detail = '',
  body?: string,
): Failed {
  return {
    ok: false,
    ...FAILURES[kind],
    retryable,
    detail,
    ...(body ? { body } : {}),
  };
}

export function buildOtpSendPayload(
  req: CodeDeliveryRequest,
  ctx: { tenantId: string; client?: AppRegistration | undefined },
): OtpSendCalloutRequest {
  const { tenantId } = ctx;
  const locale = req.locale?.toLowerCase() ?? DEFAULT_LOCALE;
  const name = ctx.client?.displayName ?? req.clientId;
  const sp: ServicePrincipalRef = {
    id: servicePrincipalObjectId(tenantId, req.clientId),
    appId: req.clientId,
    appDisplayName: name,
    displayName: name,
  };
  return {
    type: OTP_SEND_EVENT_TYPE,
    source: `/tenants/${tenantId}/applications/${req.clientId}`,
    data: {
      '@odata.type': OTP_SEND_DATA_TYPE,
      otpContext: { identifier: req.to, oneTimeCode: req.code },
      tenantId,
      authenticationEventListenerId: deterministicGuid(`${tenantId}:onOtpSend:listener`),
      customAuthenticationExtensionId: deterministicGuid(`${tenantId}:onOtpSend:extension`),
      authenticationContext: {
        correlationId:
          req.correlationId !== undefined && GUID_RE.test(req.correlationId)
            ? req.correlationId
            : randomUUID(),
        client: { ip: req.clientIp ?? DEFAULT_CLIENT_IP, locale, market: locale },
        protocol: 'OAUTH2.0',
        requestType: req.requestType,
        // No resource is known when a code is sent; the documented example repeats the app.
        clientServicePrincipal: sp,
        resourceServicePrincipal: { ...sp },
      },
    },
  };
}

function normalizeActionType(value: unknown): string {
  return typeof value === 'string' ? value.replace(/^#/, '').toLowerCase() : '';
}

/**
 * Judge the receiver's answer: success is exactly `200`, JSON, one `continueWithDefaultBehavior`
 * action. Retryable: 5xx only here (a 200 with a bad body would repeat the e-mail; 4xx is final).
 */
export function interpretOtpSendResponse(
  status: number,
  contentType: string | null,
  body: string,
): { ok: true } | Failed {
  if (status !== 200) {
    return failure('invalidStatus', status >= 500, `HTTP ${status}`, body);
  }
  const mediaType = (contentType ?? '').split(';')[0]?.trim().toLowerCase();
  if (mediaType !== 'application/json') {
    return failure('invalidContentType', false, `Content-Type ${contentType ?? '(none)'}`);
  }
  if (body.trim() === '') return failure('emptyResponse', false);
  let parsed: unknown;
  try {
    parsed = JSON.parse(body);
  } catch {
    return failure('invalidBody', false, '', body);
  }
  const actions = (parsed as { data?: { actions?: unknown } } | null)?.data?.actions;
  if (!Array.isArray(actions) || actions.length !== 1) {
    return failure('invalidActionCount', false, '', body);
  }
  const type = (actions[0] as Record<string, unknown> | null)?.['@odata.type'];
  if (normalizeActionType(type) !== CONTINUE_ACTION.toLowerCase()) {
    return failure('invalidActionType', false, '', body);
  }
  return { ok: true };
}

/** The receiver app's id (GUID) for `resource` (app id or app id URI), if it is registered. */
export function resolveCalloutAudience(store: Store, resource: string): string | undefined {
  const exact = store.apps.getByAppIdUri(resource) ?? store.apps.getByAppId(resource);
  if (exact) return exact.appId;
  // Case-insensitive for this lookup only (an upper-case GUID or app id URI in the setting).
  const wanted = resource.toLowerCase();
  const found =
    store.apps.getByAppId(wanted) ??
    store.apps
      .list({ top: 1000 })
      .find((a) => a.appId.toLowerCase() === wanted || a.appIdUri?.toLowerCase() === wanted);
  return found?.appId;
}

/** `origin + path` of the callout URL: what is safe to log (never the query). */
export function describeCalloutTarget(url: string): string {
  try {
    const u = new URL(url);
    return `${u.origin}${u.pathname}`;
  } catch {
    return '(invalid URL)';
  }
}

interface CalloutLog {
  info(message: string): void;
  warn(message: string): void;
  error(message: string): void;
}

/** The one start-up line (and the warning for a resource that is not registered). */
export function announceOtpCallout(
  callout: NonNullable<Config['otpSendCallout']>,
  store: Store,
  log: CalloutLog,
): void {
  log.info(
    `OTP send callout enabled: ${describeCalloutTarget(callout.url)} ` +
      `(resource ${callout.resource}, timeout ${callout.timeoutMs} ms, retries ${callout.maxRetries})`,
  );
  if (resolveCalloutAudience(store, callout.resource) === undefined) {
    log.warn(
      `OTP send callout resource '${callout.resource}' matches no registered application: ` +
        'no code can be sent until an app with that id or app id URI exists',
    );
  }
}

export interface OtpCalloutDeps {
  config: Config;
  store: Store;
  mintToken: (audience: string) => Promise<string>;
  log: CalloutLog;
  /** Tests. */
  fetch?: typeof fetch;
  /** Milliseconds; durations in the logs. */
  now?: () => number;
}

type Attempt = { ok: true; ms: number } | (Failed & { ms: number });

export function createOtpCalloutSender(deps: OtpCalloutDeps): CodeSender {
  const callout = deps.config.otpSendCallout;
  if (!callout) throw new Error('createOtpCalloutSender needs config.otpSendCallout');
  const { url, resource, timeoutMs, maxRetries } = callout;
  const doFetch = deps.fetch ?? fetch;
  const now = deps.now ?? ((): number => Date.now());
  const target = describeCalloutTarget(url);
  let query = '';
  try {
    query = new URL(url).search;
  } catch {
    // validated at load time
  }
  const maxAttempts = 1 + maxRetries;

  /** Query string forms and each parameter value (raw, decoded, encoded) that must not be logged. */
  const querySecrets: string[] = [];
  if (query.length > 1) {
    querySecrets.push(query, query.slice(1));
    for (const value of new URLSearchParams(query).values()) {
      if (value.length < MIN_SECRET_LENGTH) continue;
      querySecrets.push(value, encodeURIComponent(value));
      try {
        querySecrets.push(decodeURIComponent(value));
      } catch {
        // not percent-encoded
      }
    }
  }

  /** Free text that may reach the log: no URL query (whole or by value), no token. */
  const scrub = (text: string, token?: string): string => {
    let out = text.split(url).join(target);
    const secrets = [...querySecrets, ...(token ? [token] : [])].sort(
      (a, b) => b.length - a.length,
    );
    for (const secret of secrets) out = out.split(secret).join('[redacted]');
    return out;
  };

  /** A failure's log text: the whole body is scrubbed first, then cut. */
  const describeFailure = (f: Failed, token: string): string => {
    const body = f.body ? `: ${scrub(f.body, token).slice(0, BODY_EXCERPT_LENGTH)}` : '';
    const text = `${scrub(f.detail, token)}${body}`;
    return text;
  };

  async function attempt(token: string, payload: string): Promise<Attempt> {
    const started = now();
    const controller = new AbortController();
    let timedOut = false;
    const timer = setTimeout(() => {
      timedOut = true;
      controller.abort();
    }, timeoutMs);
    try {
      const res = await doFetch(url, {
        method: 'POST',
        headers: { 'content-type': 'application/json', authorization: `Bearer ${token}` },
        body: payload,
        redirect: 'manual',
        signal: controller.signal,
      });
      const body = await res.text();
      const verdict = interpretOtpSendResponse(res.status, res.headers.get('content-type'), body);
      return { ...verdict, ms: now() - started };
    } catch (err) {
      const ms = now() - started;
      if (timedOut) return { ...failure('timedOut', true), ms };
      const cause = (err as { cause?: { code?: unknown } } | null)?.cause;
      const detail =
        typeof cause?.code === 'string'
          ? cause.code
          : err instanceof Error
            ? err.message
            : String(err);
      return { ...failure('connection', true, scrub(detail, token)), ms };
    } finally {
      clearTimeout(timer);
    }
  }

  async function deliver(req: CodeDeliveryRequest): Promise<CodeDeliveryResult> {
    const who = `${req.requestType} code was sent to ${req.to} (client ${req.clientId})`;
    const audience = resolveCalloutAudience(deps.store, resource);
    if (audience === undefined) {
      const f = FAILURES.resourceNotFound;
      deps.log.error(
        `OTP send callout failed: no ${who}. ${f.name} (${f.errorCode}): resource '${resource}' ` +
          'matches no registered application',
      );
      return { delivered: false, reason: f.name, errorCode: f.errorCode };
    }
    const token = await deps.mintToken(audience);
    const payload = JSON.stringify(
      buildOtpSendPayload(req, {
        tenantId: deps.config.tenantId,
        client: deps.store.apps.getByAppId(req.clientId),
      }),
    );

    let made = 0;
    let last: (Failed & { ms: number }) | undefined;
    while (made < maxAttempts) {
      made++;
      const result = await attempt(token, payload);
      if (result.ok) {
        deps.log.info(
          `OTP send callout accepted the ${req.requestType} code for ${req.to} ` +
            `(HTTP 200, ${result.ms} ms)`,
        );
        return { delivered: true };
      }
      last = result;
      deps.log.warn(
        `OTP send callout attempt ${made}/${maxAttempts} to ${target} failed: ${result.name} ` +
          `(${result.errorCode}) after ${result.ms} ms` +
          (describeFailure(result, token) ? ` - ${describeFailure(result, token)}` : ''),
      );
      if (!result.retryable) break;
    }
    const f = last ?? { ...failure('unexpected', false), ms: 0 };
    deps.log.error(
      `OTP send callout failed after ${made} attempt(s): no ${who}. ` +
        `Last error: ${f.name} (${f.errorCode})` +
        (describeFailure(f, token) ? ` ${describeFailure(f, token)}` : ''),
    );
    return { delivered: false, reason: f.name, errorCode: f.errorCode };
  }

  return {
    async send(req) {
      try {
        return await deliver(req);
      } catch (err) {
        const f = FAILURES.unexpected;
        deps.log.error(
          `OTP send callout failed: no ${req.requestType} code was sent to ${req.to} ` +
            `(client ${req.clientId}). ${f.name} (${f.errorCode}) ` +
            scrub(err instanceof Error ? err.message : String(err)),
        );
        return { delivered: false, reason: f.name, errorCode: f.errorCode };
      }
    },
  };
}
