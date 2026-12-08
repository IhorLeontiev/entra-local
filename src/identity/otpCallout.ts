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
import {
  createCustomExtensionCaller,
  describeCalloutTarget,
  failure,
  normalizeActionType,
  parseJsonAnswer,
  resolveCalloutAudience,
  type CalloutLog,
  type CalloutFailure,
  type Failed,
} from './customExtension.js';

// Kept here for the callers that import the OTP helpers from this module.
export { describeCalloutTarget, resolveCalloutAudience, type CalloutFailure };

/**
 * The OnOtpSend custom authentication extension callout: a {@link CodeSender} that posts every
 * e-mail one-time code to a REST endpoint the way Entra External ID does, and reports a failed call
 * as an undelivered code (so no code is issued). See `docs/otp-send-callout.md`.
 *
 * The token, the `Authorization` header and the URL query are never logged. The generic caller
 * (token, POST, timeout, retries, error codes, logging) is `customExtension.ts`.
 */

export const OTP_SEND_EVENT_TYPE = 'microsoft.graph.authenticationEvent.emailOtpSend';
export const OTP_SEND_DATA_TYPE = 'microsoft.graph.onOtpSendCalloutData';
export const CONTINUE_ACTION = 'microsoft.graph.OtpSend.continueWithDefaultBehavior';

/** Fallback `client.locale`/`client.market` when the request has no `Accept-Language`. */
const DEFAULT_LOCALE = 'en-us';
const DEFAULT_CLIENT_IP = '127.0.0.1';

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
    otpContext: { identifier: string; onetimecode: string };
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
      otpContext: { identifier: req.to, onetimecode: req.code },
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

/**
 * Judge the receiver's answer: success is exactly `200`, JSON, one `continueWithDefaultBehavior`
 * action. Retryable: 5xx only here (a 200 with a bad body would repeat the e-mail; 4xx is final).
 */
export function interpretOtpSendResponse(
  status: number,
  contentType: string | null,
  body: string,
): { ok: true } | Failed {
  const answer = parseJsonAnswer(status, contentType, body);
  if (!answer.ok) return answer;
  const parsed = answer.json;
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

function noCodeSent(req: CodeDeliveryRequest): string {
  return `no ${req.requestType} code was sent to ${req.to} (client ${req.clientId})`;
}

function undelivered(f: Pick<Failed, 'name' | 'errorCode'>): CodeDeliveryResult {
  return { delivered: false, reason: f.name, errorCode: f.errorCode };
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

export function createOtpCalloutSender(deps: OtpCalloutDeps): CodeSender {
  const callout = deps.config.otpSendCallout;
  if (!callout) throw new Error('createOtpCalloutSender needs config.otpSendCallout');
  const caller = createCustomExtensionCaller({
    endpoint: callout,
    label: 'OTP send callout',
    store: deps.store,
    mintToken: deps.mintToken,
    log: deps.log,
    ...(deps.fetch !== undefined ? { fetch: deps.fetch } : {}),
    ...(deps.now !== undefined ? { now: deps.now } : {}),
  });

  return {
    async send(req) {
      const result = await caller.call({
        buildPayload: () =>
          buildOtpSendPayload(req, {
            tenantId: deps.config.tenantId,
            client: deps.store.apps.getByAppId(req.clientId),
          }),
        interpret: (status, contentType, body) => {
          const verdict = interpretOtpSendResponse(status, contentType, body);
          return verdict.ok ? { ok: true, value: undefined } : verdict;
        },
        describeSuccess: (ms) =>
          `OTP send callout accepted the ${req.requestType} code for ${req.to} (HTTP 200, ${ms} ms)`,
        describeOutcome: noCodeSent(req),
      });
      return result.ok ? { delivered: true } : undelivered(result);
    },
  };
}
