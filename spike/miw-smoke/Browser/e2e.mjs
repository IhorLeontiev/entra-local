// msal-browser 5 redirect sign-in against entra-local (CIAM issuer) driven by Playwright.
// Env: EL_PORT (8443), API_URL (optional, e.g. http://localhost:5100: the M.I.W. API to call with the token)
import { build } from 'esbuild';
import { chromium } from 'playwright';
import http from 'node:http';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const dir = path.dirname(fileURLToPath(import.meta.url));
const port = process.env.EL_PORT ?? '8443';
const tenantId = '11111111-1111-1111-1111-111111111111';
const apiAppId = 'cccccccc-0000-0000-0000-000000000005';
const cfg = { port, tenantId, apiAppId, clientId: 'cccccccc-0000-0000-0000-000000000004' }; // seeded SPA, redirect http://localhost:5173
const ciamIssuer = `https://${tenantId}.ciamlogin.com/${tenantId}/v2.0`;

await build({ entryPoints: [path.join(dir, 'app.js')], bundle: true, outfile: path.join(dir, 'dist/bundle.js'), format: 'iife', logLevel: 'error' });
const html = readFileSync(path.join(dir, 'index.html'), 'utf8').replace(/\/\*CFG\*\/.*\/\*CFG\*\//, JSON.stringify(cfg));
const server = http.createServer((req, res) => {
  if (req.url.startsWith('/bundle.js')) { res.setHeader('content-type', 'text/javascript'); res.end(readFileSync(path.join(dir, 'dist/bundle.js'))); }
  else { res.setHeader('content-type', 'text/html'); res.end(html); }
}).listen(5173, 'localhost');

const decode = (jwt) => JSON.parse(Buffer.from(jwt.split('.')[1], 'base64url').toString());
const results = {};
const browser = await chromium.launch();
try {
  const ctx = await browser.newContext({ ignoreHTTPSErrors: true });
  const page = await ctx.newPage();
  page.on('console', (m) => console.log('[browser]', m.type(), m.text()));
  page.on('requestfailed', (r) => console.log('[requestfailed]', r.url(), r.failure()?.errorText));

  // 1. Redirect sign-in through the emulator's username/password form (REQUIRE_PASSWORD=true).
  await page.goto('http://localhost:5173/?action=login');
  await page.waitForURL(`https://localhost:${port}/**`);
  console.log('authorize URL:', page.url().split('&').slice(0, 3).join('&'));
  await page.fill('#el-username', 'spike@entralocal.dev');
  await page.fill('#el-password', 'Spike-Test-1!');
  await page.click('button.primary');
  await page.waitForURL('http://localhost:5173/**');
  await page.waitForFunction(() => window.__result !== undefined, null, { timeout: 15000 });
  const r = await page.evaluate(() => window.__result);
  results.signIn = r;
  if (r.accessToken) {
    const at = decode(r.accessToken);
    console.log('access token claims:', JSON.stringify({ iss: at.iss, aud: at.aud, scp: at.scp, tid: at.tid, oid: at.oid, ver: at.ver }));
    console.log('id token iss:', r.idTokenClaims?.iss, '| account:', JSON.stringify(r.account), '| silent/refresh fromCache:', r.silentFromCache, r.refreshedFromCache);
    results.iss_ok = at.iss === ciamIssuer && r.idTokenClaims?.iss === ciamIssuer;
    if (process.env.API_URL) {
      const res = await fetch(`${process.env.API_URL}/whoami`, { headers: { authorization: `Bearer ${r.accessToken}` } });
      results.apiStatus = res.status;
      console.log('API /whoami with browser token:', res.status);
    }
  } else console.log('SIGN-IN FAILED:', JSON.stringify(r));

  // 2. logoutRedirect.
  await page.evaluate(() => { window.__result = undefined; });
  await page.goto('http://localhost:5173/?action=logout');
  await page.waitForTimeout(1500);
  console.log('after logout start URL:', page.url());
  // end_session may show an interstitial / redirect back
  await page.waitForURL('http://localhost:5173/**', { timeout: 10000 }).catch(() => console.log('did not return to SPA; at', page.url()));
  await page.goto('http://localhost:5173/');
  await page.waitForFunction(() => window.__result !== undefined, null, { timeout: 15000 });
  results.afterLogout = await page.evaluate(() => window.__result);
  console.log('after logout state:', JSON.stringify(results.afterLogout));
} finally { await browser.close(); server.close(); }
console.log('RESULTS', JSON.stringify({ iss_ok: results.iss_ok, apiStatus: results.apiStatus, signedIn: results.signIn?.state, afterLogout: results.afterLogout?.state }));
