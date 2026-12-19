// Phone app in a real (headless) browser at iPhone 12 size, with made-up sessions served through the real Worker code.
import test from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import { createRequire } from 'node:module';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { loadCrypto, newVapidJwk, fakeEnv, worker } from './helpers.mjs';

const require = createRequire(import.meta.url);
let playwright = null; try { playwright = require('playwright'); } catch {}
const pub = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../public');
const SECRET = 'q7Zk3vXw9LmN2pRt5YbH8cDfG1jKsUaE4oWiTe6VxQ0';
const C = loadCrypto();
const types = { '.html': 'text/html', '.js': 'text/javascript', '.png': 'image/png', '.webmanifest': 'application/manifest+json' };

test('phone app shows the card, sets a project, mutes', { skip: !playwright && 'playwright not installed' }, async () => {
  const env = fakeEnv(await newVapidJwk(), async () => new Response(null, { status: 201 }));
  env.ASSETS = { fetch: async (req) => { const p = new URL(req.url).pathname.replace(/^\/$/, '/index.html'); try { return new Response(readFileSync(path.join(pub, p)), { headers: { 'content-type': types[path.extname(p)] || 'text/plain' } }); } catch { return new Response('nf', { status: 404 }); } } };
  const server = http.createServer(async (req, res) => {
    const chunks = []; for await (const c of req) chunks.push(c);
    const r = await worker.fetch(new Request('http://' + req.headers.host + req.url, { method: req.method, headers: req.headers, body: ['GET', 'HEAD'].includes(req.method) ? undefined : Buffer.concat(chunks) }), env);
    res.writeHead(r.status, Object.fromEntries(r.headers)); res.end(Buffer.from(await r.arrayBuffer()));
  }).listen(0, '127.0.0.1');
  await new Promise((r) => server.on('listening', r));
  const base = 'http://127.0.0.1:' + server.address().port, keys = await C.deriveKeys(SECRET), now = Date.now(), min = 60000;
  const api = (m, p, b) => fetch(base + p, { method: m, headers: { authorization: 'Bearer ' + keys.token, 'content-type': 'application/json' }, body: b && JSON.stringify(b) }).then((r) => r.json());
  const put = async (sessions) => api('PUT', '/api/state', { blob: await C.encrypt(keys, { v: 1, bigOk: true, projects: ['Billing', 'Docs'], sessions }) });
  const s = (k, kind, title, project, mins, extra = {}) => ({ k, kind, title, project, reason: '', since: now - mins * min, ...extra });
  await put([
    s('local_a', 'needs', 'Refactor billing', 'Billing', 4, { reason: 'Waiting for permission', link: 'https://claude.ai/code/session_01AbCdEfGh1234' }),
    s('local_b', 'needs', 'Which database?', 'No project', 31, { reason: 'Asked a question' }),
    s('local_c', 'working', 'Write docs', 'Docs', 12), s('local_d', 'done', '<img src=x onerror=alert(1)>', 'Docs', 95),
    s('local_e', 'parked', 'Old experiment', 'No project', 3000),
  ]);

  const browser = await playwright.chromium.launch();
  try {
    const ctx = await browser.newContext({ viewport: { width: 390, height: 844 }, deviceScaleFactor: 2, isMobile: true, hasTouch: true });
    const page = await ctx.newPage(); const errors = []; page.on('pageerror', (e) => errors.push(e.message)); page.on('dialog', (d) => { errors.push('dialog ' + d.message()); d.dismiss(); });
    await page.goto(base + '/');
    assert.ok(await page.locator('#pair').isVisible(), 'unpaired phone shows the pairing screen');
    await page.fill('#code', 'too short'); await page.click('#connect');
    assert.match(await page.textContent('#pairmsg'), /not a pairing code/);
    await page.fill('#code', SECRET); await page.click('#connect');
    await page.waitForSelector('.row');
    assert.equal(await page.textContent('#summary'), '2 need you  ·  1 working');
    assert.deepEqual(await page.locator('.sec').allTextContents(), ['Needs you2', 'Working1', 'Done1', '▸ Parked1']);
    assert.equal(await page.locator('.row').count(), 4, 'parked is collapsed');
    assert.match(await page.locator('.row').first().textContent(), /Refactor billing.*4 min.*Billing · Waiting for permission/);
    assert.equal(await page.locator('img').count(), 0, 'titles are text, never markup');
    await page.screenshot({ path: process.env.SHOT_DIR ? path.join(process.env.SHOT_DIR, 'phone-card.png') : undefined });

    await page.click('.sec.fold'); assert.equal(await page.locator('.row').count(), 5);
    await page.locator('.row').first().click();
    assert.equal(await page.locator('.row.open a').getAttribute('href'), 'https://claude.ai/code/session_01AbCdEfGh1234');
    await page.click('.row.open >> text=Set project'); await page.click('#chips >> text=Docs');
    const cmds = []; for (const m of env.mems.values()) cmds.push(...(m.get('cmds') || []));
    assert.equal(cmds.length, 1); assert.deepEqual(await C.decrypt(keys, cmds[0]), { ...(await C.decrypt(keys, cmds[0])), k: 'local_a', project: 'Docs' });
    assert.match(await page.locator('.row').first().textContent(), /Docs · Waiting/, 'shown at once, before the PC confirms');
    if (process.env.SHOT_DIR) await page.screenshot({ path: path.join(process.env.SHOT_DIR, 'phone-parked.png') });

    await page.click('#gear'); await page.check('#mute');
    await page.waitForFunction(() => document.getElementById('mute').checked);
    assert.equal((await api('GET', '/api/state')).muted, true);
    await page.click('#pushbtn');
    assert.match(await page.textContent('#setmsg'), /Home Screen/, 'outside the Home Screen app it explains what to do');
    if (process.env.SHOT_DIR) await page.screenshot({ path: path.join(process.env.SHOT_DIR, 'phone-settings.png') });
    await page.click('#setclose');

    await put([]); await page.reload(); await page.waitForSelector('.empty');
    assert.equal(await page.textContent('#summary'), 'All quiet');
    assert.deepEqual(errors, []);
  } finally { await browser.close(); server.close(); }
});
