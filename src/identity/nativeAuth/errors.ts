import type { FastifyReply } from 'fastify';
import { sendOAuthError, type OAuthErrorOptions } from '../oauthErrors.js';

/**
 * The only place for native-authentication error codes and texts. Every error is HTTP 400 with the
 * canonical AADSTS-style body (`oauthErrors.ts`); `correlation_id` echoes `client-request-id`.
 * Values marked provisional are guesses at Entra External ID's wire contract, to be replaced from
 * golden fixtures captured against a real tenant.
 */

export type NativeErrorPreset = Omit<OAuthErrorOptions, 'correlationId' | 'status'>;

/** Send a native-auth error (always HTTP 400). */
export function sendNativeError(
  reply: FastifyReply,
  options: NativeErrorPreset,
  correlationId: string,
): FastifyReply {
  return sendOAuthError(reply, { ...options, status: 400, correlationId });
}

export function missingParam(name: string): NativeErrorPreset {
  return {
    error: 'invalid_request',
    errorCodes: [900144],
    description: `AADSTS900144: The request body must contain the following parameter: '${name}'.`,
  };
}

// provisional: replace from golden fixtures
export function missingRedirect(): NativeErrorPreset {
  return {
    error: 'invalid_request',
    errorCodes: [900144],
    description: "AADSTS900144: The 'challenge_type' parameter must include 'redirect'.",
  };
}

// provisional: replace from golden fixtures (error code, 400 versus 401)
export function unknownClient(clientId: string, tenantId: string): NativeErrorPreset {
  return {
    error: 'invalid_client',
    errorCodes: [700016],
    description: `AADSTS700016: Application with identifier '${clientId}' was not found in the directory '${tenantId}'.`,
  };
}

// provisional: replace from golden fixtures (error code)
export function confidentialClient(): NativeErrorPreset {
  return {
    error: 'unauthorized_client',
    errorCodes: [700016],
    description: 'Native authentication is only available to public clients.',
  };
}

export function userNotFound(): NativeErrorPreset {
  return {
    error: 'user_not_found',
    errorCodes: [50034],
    description: 'AADSTS50034: The user account does not exist in this directory.',
  };
}

// provisional: replace from golden fixtures
export function invalidContinuation(): NativeErrorPreset {
  return {
    error: 'invalid_grant',
    errorCodes: [50013],
    description: 'AADSTS50013: The continuation token is invalid.',
  };
}

// provisional: replace from golden fixtures
export function expiredContinuation(): NativeErrorPreset {
  return {
    error: 'expired_token',
    errorCodes: [70020],
    description: 'AADSTS70020: The continuation token has expired.',
  };
}

// provisional: replace from golden fixtures
export function wrongStep(): NativeErrorPreset {
  return {
    error: 'invalid_grant',
    errorCodes: [90100],
    description: 'AADSTS90100: The continuation token was not issued for this grant type.',
  };
}

export function wrongPassword(): NativeErrorPreset {
  return {
    error: 'invalid_grant',
    errorCodes: [50126],
    description: 'AADSTS50126: Error validating credentials due to invalid username or password.',
  };
}

export function userDisabled(): NativeErrorPreset {
  return {
    error: 'invalid_grant',
    errorCodes: [50057],
    description: 'AADSTS50057: The user account is disabled.',
  };
}

export function userGone(): NativeErrorPreset {
  return {
    error: 'invalid_grant',
    errorCodes: [50034],
    description: 'AADSTS50034: The user account does not exist in this directory.',
  };
}

export function invalidOob(): NativeErrorPreset {
  return {
    error: 'invalid_grant',
    errorCodes: [50181],
    suberror: 'invalid_oob_value',
    // provisional: replace from golden fixtures
    description: 'AADSTS50181: The one-time code is incorrect.',
  };
}

export function invalidScope(): NativeErrorPreset {
  return {
    error: 'invalid_scope',
    errorCodes: [70011],
    description: "AADSTS70011: The provided value for the input parameter 'scope' is not valid.",
  };
}

// provisional: replace from golden fixtures
export function codeSendFailed(): NativeErrorPreset {
  return {
    error: 'server_error',
    errorCodes: [90099],
    description: 'We could not send the verification code. Please try again.',
  };
}
