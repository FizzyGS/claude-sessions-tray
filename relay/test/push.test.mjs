import test from 'node:test';
import assert from 'node:assert/strict';
import { webcrypto as c } from 'node:crypto';
import { encryptPayload, unb64u, b64u, vapidHeader, vapidPublic } from '../src/push.js';

// RFC 8291 appendix A: the one published example, byte for byte.
test('push encryption matches the RFC 8291 test vector', async () => {
  const asPublic = unb64u('BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8');
  const jwk = { kty: 'EC', crv: 'P-256', d: 'yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw', x: b64u(asPublic.slice(1, 33)), y: b64u(asPublic.slice(33)) };
  const out = await encryptPayload('When I grow up, I want to be a watermelon',
    'BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4', 'BTBZMqHH6r4Tts7J_aSIgg',
    { publicRaw: asPublic, privateJwk: jwk }, unb64u('DGv6ra1nlYgDCS1FRnbzlw'));
  const header = unb64u('DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8');
  const ct = unb64u('8pfeW0KbunFT06SuDKoJH9Ql87S1QUrdirN6GcG7sFz1y1sqLgVi1VhjVkHsUoEsbI_0LpXMuGvnzQ');
  const expected = new Uint8Array(header.length + ct.length); expected.set(header); expected.set(ct, header.length);
  assert.equal(header.length, 86);
  assert.equal(b64u(out), b64u(expected));
});

test('VAPID header verifies with the public key it advertises', async () => {
  const kp = await c.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, true, ['sign', 'verify']);
  const jwk = await c.subtle.exportKey('jwk', kp.privateKey);
  const h = await vapidHeader(jwk, 'https://web.push.apple.com/abc', 'https://example.workers.dev', 1_700_000_000_000);
  const [, t, k] = /^vapid t=(\S+), k=(\S+)$/.exec(h);
  const [head, body, sig] = t.split('.');
  assert.equal(k, vapidPublic(jwk));
  const pub = await c.subtle.importKey('raw', unb64u(k), { name: 'ECDSA', namedCurve: 'P-256' }, false, ['verify']);
  assert.ok(await c.subtle.verify({ name: 'ECDSA', hash: 'SHA-256' }, pub, unb64u(sig), new TextEncoder().encode(head + '.' + body)));
  const claims = JSON.parse(new TextDecoder().decode(unb64u(body)));
  assert.equal(claims.aud, 'https://web.push.apple.com'); assert.equal(claims.sub, 'https://example.workers.dev');
});
