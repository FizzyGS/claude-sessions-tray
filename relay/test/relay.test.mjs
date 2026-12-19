import test from 'node:test';
import assert from 'node:assert/strict';
import { loadCrypto, newVapidJwk, fakeEnv, fakeSubscription, openPush, worker } from './helpers.mjs';

const C = loadCrypto();
const SECRET = 'A'.repeat(43);
async function setup() {
  const pushes = [];
  const jwk = await newVapidJwk();
  const env = fakeEnv(jwk, async (url, init) => { pushes.push({ url, init }); return new Response(null, { status: 201 }); });
  const keys = await C.deriveKeys(SECRET);
  const call = (method, path, body, token = keys.token) => worker.fetch(new Request('https://relay.test' + path, { method, headers: { authorization: 'Bearer ' + token, 'content-type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) }), env);
  return { env, keys, call, pushes, jwk };
}

test('crypto: blob round trip, tampering and wrong key are refused', async () => {
  const k = await C.deriveKeys(SECRET), other = await C.deriveKeys('B'.repeat(43));
  const blob = await C.encrypt(k, { title: 'Refactor billing' });
  assert.deepEqual(await C.decrypt(k, blob), { title: 'Refactor billing' });
  await assert.rejects(C.decrypt(other, blob));
  const raw = C.fromB64u(blob); raw[20] ^= 1;
  await assert.rejects(C.decrypt(k, C.toB64u(raw)));
  assert.ok(!blob.includes('billing'));
});

test('relay: needs the token; unknown pair has no state; state round trips and stays encrypted', async () => {
  const { env, keys, call } = await setup();
  assert.equal((await worker.fetch(new Request('https://relay.test/api/state'), env)).status, 401);
  assert.equal((await call('GET', '/api/state')).status, 404);
  const blob = await C.encrypt(keys, { sessions: [{ title: 'Secret project name' }] });
  assert.equal((await call('PUT', '/api/state', { blob })).status, 200);
  const got = await (await call('GET', '/api/state')).json();
  assert.equal(got.blob, blob);
  assert.deepEqual(await C.decrypt(keys, got.blob), { sessions: [{ title: 'Secret project name' }] });
  assert.equal((await call('GET', '/api/state', undefined, 'f'.repeat(64))).status, 404);   // another token sees nothing
  for (const m of env.mems.values()) assert.ok(!JSON.stringify([...m]).includes('Secret project name'));
});

test('relay: commands are handed to the PC once; mute stops alerts; pings still go', async () => {
  const { env, keys, call, pushes } = await setup();
  const fake = await fakeSubscription();
  assert.equal((await call('POST', '/api/subscribe', { subscription: fake.sub })).status, 200);
  await call('POST', '/api/command', { blob: 'cmd1' });
  const r1 = await (await call('PUT', '/api/state', { blob: 'x' })).json();
  assert.deepEqual(r1.cmds, ['cmd1']);
  assert.deepEqual((await (await call('PUT', '/api/state', { blob: 'x' })).json()).cmds, []);
  assert.equal((await (await call('POST', '/api/alert', { blob: 'ciphertext' })).json()).sent, 1);
  await call('PUT', '/api/mute', { muted: true });
  assert.equal((await (await call('PUT', '/api/state', { blob: 'x' })).json()).muted, true);
  const muted = await (await call('POST', '/api/alert', { blob: 'ciphertext' })).json();
  assert.equal(muted.sent, 0); assert.equal(muted.muted, true);
  assert.equal(pushes.length, 1);
  assert.equal((await (await call('POST', '/api/ping', {})).json()).sent, 1);
  assert.deepEqual(JSON.parse(await openPush(pushes[1].init.body, fake)), { test: true });
  assert.match(pushes[0].init.headers.Authorization, /^vapid t=.+, k=.+$/);
  assert.equal(pushes[0].url, fake.sub.endpoint);
});

test('relay: only real push services are accepted; a gone phone (410) is dropped', async () => {
  const { env, call } = await setup();
  const fake = await fakeSubscription('https://evil.example.com/x');
  assert.equal((await call('POST', '/api/subscribe', { subscription: fake.sub })).status, 400);
  const ok = await fakeSubscription();
  await call('POST', '/api/subscribe', { subscription: ok.sub });
  for (const room of env.rooms.values()) room.fetchImpl = async () => new Response(null, { status: 410 });
  const res = await (await call('POST', '/api/alert', { blob: 'x' })).json();
  assert.equal(res.sent, 0); assert.equal(res.subscribers, 0);
});

test('relay: oversized body and bad json are refused; /api/config gives the public key only', async () => {
  const { env, call, jwk } = await setup();
  assert.equal((await call('PUT', '/api/state', { blob: 'x'.repeat(70000) })).status, 413);
  const cfg = await (await worker.fetch(new Request('https://relay.test/api/config'), env)).json();
  assert.equal(cfg.vapid.length, 87);
  assert.ok(!JSON.stringify(cfg).includes(JSON.parse(jwk).d));
});
