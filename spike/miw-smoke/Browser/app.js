// Mirrors a consumer admin SPA's MSAL configuration for an External ID tenant,
// with the authority pointing at entra-local instead of <tenant>.ciamlogin.com.
import { PublicClientApplication, BrowserCacheLocation } from '@azure/msal-browser';

const cfg = window.__CFG__;
const redirectUri = window.location.protocol + '//' + window.location.host;
const authority = `https://localhost:${cfg.port}/${cfg.tenantId}`;
const knownAuthorities = [...new Set([`localhost:${cfg.port}`, `${cfg.tenantId}.ciamlogin.com`])];
const scopes = [`api://${cfg.apiAppId}/All`];

const msal = new PublicClientApplication({
  auth: { clientId: cfg.clientId, authority, knownAuthorities, redirectUri, postLogoutRedirectUri: redirectUri },
  cache: { cacheLocation: BrowserCacheLocation.LocalStorage },
});

const out = (o) => { window.__result = o; document.getElementById('out').textContent = JSON.stringify(o, null, 2); };
const err = (e) => ({ error: true, name: e?.name, errorCode: e?.errorCode, message: e?.message ?? String(e) });

(async () => {
  try {
    await msal.initialize();
    const params = new URLSearchParams(location.search);
    if (params.get('action') === 'logout') {
      const account = msal.getAllAccounts()[0];
      await msal.logoutRedirect({ account });
      return;
    }
    const redirectResult = await msal.handleRedirectPromise();
    if (!redirectResult && msal.getAllAccounts().length === 0) {
      if (params.get('action') === 'login') {
        await msal.loginRedirect({ scopes, extraQueryParameters: { ui_locales: 'en' } });
      } else {
        out({ state: 'signed-out', accounts: 0 });
      }
      return;
    }
    const account = redirectResult?.account ?? msal.getAllAccounts()[0];
    msal.setActiveAccount(account);
    const silent = await msal.acquireTokenSilent({ scopes, account });
    const refreshed = await msal.acquireTokenSilent({ scopes, account, forceRefresh: true });
    out({
      state: 'signed-in',
      fromRedirect: !!redirectResult,
      account: { username: account.username, tenantId: account.tenantId, authorityType: account.authorityType },
      accessToken: refreshed.accessToken,
      silentFromCache: silent.fromCache,
      refreshedFromCache: refreshed.fromCache,
      idTokenClaims: refreshed.idTokenClaims,
      scopes: refreshed.scopes,
    });
  } catch (e) { out(err(e)); }
})();
