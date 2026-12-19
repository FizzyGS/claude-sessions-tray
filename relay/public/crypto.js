// Shared by the phone page, the service worker and the tests. Plain script (no import/export) so a classic service worker can importScripts it.
// Pairing secret S (32 random bytes, base64url) -> HKDF-SHA256 -> three keys: enc (AES-CBC), mac (HMAC-SHA256), auth (the relay token).
// Blob = base64url( iv[16] | AES-CBC ciphertext | HMAC-SHA256(iv|ciphertext)[32] ). The C# side (Relay.cs) implements the same format.
(function (root) {
  const enc = new TextEncoder(), dec = new TextDecoder();
  const subtle = () => globalThis.crypto.subtle;

  function toB64u(bytes) {
    let s = ''; for (const b of bytes) s += String.fromCharCode(b);
    return btoa(s).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  }
  function fromB64u(str) {
    str = String(str).replace(/-/g, '+').replace(/_/g, '/'); while (str.length % 4) str += '=';
    const s = atob(str), out = new Uint8Array(s.length); for (let i = 0; i < s.length; i++) out[i] = s.charCodeAt(i); return out;
  }
  const hex = (bytes) => Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');

  async function hkdf(secret, info) {
    const k = await subtle().importKey('raw', secret, 'HKDF', false, ['deriveBits']);
    return new Uint8Array(await subtle().deriveBits({ name: 'HKDF', hash: 'SHA-256', salt: new Uint8Array(0), info: enc.encode(info) }, k, 256));
  }

  function validSecret(s) { return typeof s === 'string' && /^[A-Za-z0-9_-]{43}$/.test(s.trim()); }

  async function deriveKeys(secretText) {
    if (!validSecret(secretText)) throw new Error('bad pairing code');
    const s = fromB64u(secretText.trim());
    const [e, m, a] = await Promise.all([hkdf(s, 'claude-sessions/enc'), hkdf(s, 'claude-sessions/mac'), hkdf(s, 'claude-sessions/auth')]);
    return {
      enc: await subtle().importKey('raw', e, 'AES-CBC', false, ['encrypt', 'decrypt']),
      mac: await subtle().importKey('raw', m, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign', 'verify']),
      token: hex(a),
    };
  }

  async function encrypt(keys, obj) {
    const iv = globalThis.crypto.getRandomValues(new Uint8Array(16));
    const ct = new Uint8Array(await subtle().encrypt({ name: 'AES-CBC', iv }, keys.enc, enc.encode(JSON.stringify(obj))));
    const body = new Uint8Array(16 + ct.length); body.set(iv); body.set(ct, 16);
    const tag = new Uint8Array(await subtle().sign('HMAC', keys.mac, body));
    const out = new Uint8Array(body.length + 32); out.set(body); out.set(tag, body.length);
    return toB64u(out);
  }

  async function decrypt(keys, blob) {
    const all = fromB64u(blob);
    if (all.length < 16 + 16 + 32) throw new Error('blob too short');
    const body = all.slice(0, all.length - 32), tag = all.slice(all.length - 32);
    if (!(await subtle().verify('HMAC', keys.mac, tag, body))) throw new Error('bad mac');
    const pt = await subtle().decrypt({ name: 'AES-CBC', iv: body.slice(0, 16) }, keys.enc, body.slice(16));
    return JSON.parse(dec.decode(pt));
  }

  const api = { toB64u, fromB64u, hex, validSecret, deriveKeys, encrypt, decrypt };
  root.CSCrypto = api;
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
})(typeof self !== 'undefined' ? self : globalThis);
