import { readFileSync } from 'node:fs';
import { webcrypto } from 'node:crypto';
import { Room } from '../src/index.js';
import worker from '../src/index.js';

export function loadCrypto() {   // public/crypto.js is a classic script; load it like a browser would
  const m = { exports: {} };
  new Function('module', readFileSync(new URL('../public/crypto.js', import.meta.url), 'utf8'))(m);
  return m.exports;
}

export async function newVapidJwk() {
  const kp = await webcrypto.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, true, ['sign']);
  return JSON.stringify(await webcrypto.subtle.exportKey('jwk', kp.privateKey));
}

// An in-memory stand-in for Durable Objects: one Room per name, Map-backed storage.
export function fakeEnv(vapidJwk, pushFetch) {
  const rooms = new Map(), mems = new Map();
  const ROOM = {
    idFromName: (n) => n,
    get: (id) => {
      if (!rooms.has(id)) {
        const mem = new Map(); mems.set(id, mem);
        const r = new Room({ storage: { get: async (k) => mem.get(k), put: async (k, v) => { mem.set(k, structuredClone(v)); } } }, { VAPID_JWK: vapidJwk });
        r.fetchImpl = pushFetch;
        rooms.set(id, r);
      }
      return { fetch: (req) => rooms.get(id).fetch(req) };
    },
  };
  return { ROOM, VAPID_JWK: vapidJwk, ASSETS: { fetch: async () => new Response('asset') }, rooms, mems };
}
export { worker };

// A phone's push subscription made of real keys, so tests can open what the relay sends.
export async function fakeSubscription(endpoint = 'https://web.push.apple.com/fake-device') {
  const kp = await webcrypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits']);
  const pub = new Uint8Array(await webcrypto.subtle.exportKey('raw', kp.publicKey));
  const auth = webcrypto.getRandomValues(new Uint8Array(16));
  const b = (u) => Buffer.from(u).toString('base64url');
  return { sub: { endpoint, keys: { p256dh: b(pub), auth: b(auth) } }, priv: kp.privateKey, pub, auth };
}

// What the phone's browser does with a push: RFC 8291 decryption, written separately from src/push.js.
export async function openPush(body, fake) {
  const salt = body.slice(0, 16), idlen = body[20], asPub = body.slice(21, 21 + idlen), ct = body.slice(21 + idlen);
  const hk = async (ikm, s, info, n) => new Uint8Array(await webcrypto.subtle.deriveBits({ name: 'HKDF', hash: 'SHA-256', salt: s, info }, await webcrypto.subtle.importKey('raw', ikm, 'HKDF', false, ['deriveBits']), n * 8));
  const asKey = await webcrypto.subtle.importKey('raw', asPub, { name: 'ECDH', namedCurve: 'P-256' }, false, []);
  const ecdh = new Uint8Array(await webcrypto.subtle.deriveBits({ name: 'ECDH', public: asKey }, fake.priv, 256));
  const te = new TextEncoder();
  const ikm = await hk(ecdh, fake.auth, Buffer.concat([te.encode('WebPush: info\0'), fake.pub, asPub]), 32);
  const cek = await hk(ikm, salt, te.encode('Content-Encoding: aes128gcm\0'), 16), nonce = await hk(ikm, salt, te.encode('Content-Encoding: nonce\0'), 12);
  const pt = new Uint8Array(await webcrypto.subtle.decrypt({ name: 'AES-GCM', iv: nonce }, await webcrypto.subtle.importKey('raw', cek, 'AES-GCM', false, ['decrypt']), ct));
  if (pt[pt.length - 1] !== 2) throw new Error('bad padding delimiter');
  return new TextDecoder().decode(pt.slice(0, -1));
}
