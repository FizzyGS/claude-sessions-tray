// Full chain with made-up sessions: real C# RelaySender -> real Worker code over HTTP -> push captured and opened like a phone would.
import test from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import { execFileSync, spawn } from 'node:child_process';
import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { loadCrypto, newVapidJwk, fakeEnv, fakeSubscription, openPush, worker } from './helpers.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const has = (c) => { try { execFileSync('which', [c]); return true; } catch { return false; } };
const SECRET = 'q7Zk3vXw9LmN2pRt5YbH8cDfG1jKsUaE4oWiTe6VxQ0';
const C = loadCrypto();

test('PC sender -> relay -> phone', { skip: !has('mcs') && !has('mono') && 'mono (mcs) not installed' }, async () => {
  const dir = mkdtempSync(path.join(tmpdir(), 'cs-e2e-')), exe = path.join(dir, 'RelayTests.exe');
  execFileSync('mcs', ['-nologo', '-out:' + exe, '-r:System.Web.Extensions.dll', '-r:System.Core.dll', path.join(root, 'Relay.cs'), path.join(root, 'SessionStore.cs'), path.join(root, 'tests/RelayTests.cs')], { stdio: 'pipe' });

  // C# and JS must agree on keys and blob format, both ways
  const keys = await C.deriveKeys(SECRET);
  assert.equal(execFileSync('mono', [exe, 'token', SECRET]).toString().trim(), keys.token);
  assert.equal((await C.decrypt(keys, execFileSync('mono', [exe, 'encrypt', SECRET, '{"a":"héllo ✓"}']).toString().trim())).a, 'héllo ✓');
  assert.equal(execFileSync('mono', [exe, 'decrypt', SECRET, await C.encrypt(keys, { a: 'x' })]).toString().trim(), '{"a":"x"}');
  assert.equal(execFileSync('mono', [exe, 'link', 'session_01AbCdEfGh1234']).toString().trim(), 'https://claude.ai/code/session_01AbCdEfGh1234');
  assert.equal(execFileSync('mono', [exe, 'link', 'cse_01AbCdEfGh1234']).toString().trim(), 'https://claude.ai/code/session_01AbCdEfGh1234');
  assert.equal(execFileSync('mono', [exe, 'link', 'weird id/../x']).toString().trim(), 'none');

  const pushes = [];
  const env = fakeEnv(await newVapidJwk(), async (url, init) => { pushes.push({ url, body: init.body }); return new Response(null, { status: 201 }); });
  const server = http.createServer(async (req, res) => {
    const chunks = []; for await (const c of req) chunks.push(c);
    const r = await worker.fetch(new Request('http://' + req.headers.host + req.url, { method: req.method, headers: req.headers, body: ['GET', 'HEAD'].includes(req.method) ? undefined : Buffer.concat(chunks) }), env);
    res.writeHead(r.status, Object.fromEntries(r.headers)); res.end(Buffer.from(await r.arrayBuffer()));
  }).listen(0, '127.0.0.1');
  await new Promise((r) => server.on('listening', r));
  const url = 'http://127.0.0.1:' + server.address().port;
  const api = (m, p, b) => fetch(url + p, { method: m, headers: { authorization: 'Bearer ' + keys.token, 'content-type': 'application/json' }, body: b && JSON.stringify(b) });

  try {
    const phone = await fakeSubscription();
    await api('POST', '/api/subscribe', { subscription: phone.sub });
    await api('POST', '/api/command', { blob: await C.encrypt(keys, { k: 'local_b2', project: 'Docs v2', ts: 1 }) });   // phone sets a project
    await api('POST', '/api/command', { blob: 'not-a-valid-blob' });                                                  // junk must be ignored

    const out = await new Promise((resolve, reject) => {
      const p = spawn('mono', [exe, 'e2e', url, SECRET]); let s = '';
      p.stdout.on('data', (d) => (s += d)); p.stderr.on('data', (d) => (s += d)); p.on('close', (code) => (code === 0 ? resolve(s) : reject(new Error(s))));
    });
    assert.match(out, /project for b2: Docs v2/);

    // what the phone sees
    const st = await (await api('GET', '/api/state')).json();
    const snap = await C.decrypt(keys, st.blob);
    const by = Object.fromEntries(snap.sessions.map((s) => [s.k, s]));
    assert.equal(by.local_a1.kind, 'needs'); assert.equal(by.local_a1.reason, 'Waiting for permission'); assert.equal(by.local_a1.project, 'Billing');
    assert.equal(by.local_a1.link, 'https://claude.ai/code/session_01AbCdEfGh1234'); assert.equal(by.local_b2.link, undefined);
    assert.equal(by.local_c3.kind, 'parked'); assert.ok(Math.abs(Date.now() - st.at) < 60000); assert.equal(snap.v, 1);
    assert.ok(snap.sessions.every((s) => !('cwd' in s)));

    // exactly one "needs" and one "done" push, readable only after both decryptions
    assert.equal(pushes.length, 2, 'one alert per transition, none for the baseline or the repeat');
    const alerts = [];
    for (const p of pushes) alerts.push(await C.decrypt(keys, JSON.parse(await openPush(p.body, phone)).b));
    const needs = alerts.find((a) => a.k === 'needs'), done = alerts.find((a) => a.k === 'done');
    assert.deepEqual([needs.title, needs.project, needs.reason], ['Refactor billing', 'Billing', 'Waiting for permission']);
    assert.deepEqual([done.title, done.project], ['Write docs', 'Docs']);

    // nothing readable on the relay or in what the push service sees
    const everything = JSON.stringify([...env.mems.values()].map((m) => [...m])) + pushes.map((p) => Buffer.from(p.body).toString('latin1')).join('');
    for (const word of ['Refactor billing', 'Write docs', 'Billing', 'Old experiment', 'permission']) assert.ok(!everything.includes(word), word + ' leaked');
  } finally { server.close(); }
});
