// Relay: stores one encrypted snapshot per paired PC and forwards encrypted alerts as web push.
// It never sees titles, project names or reasons: the PC encrypts them with the pairing secret and only the phone can open them.
// What it does see: a hash of the token (which pair), blob sizes, times, the mute flag, and the phone's push subscription.
import { sendPush, vapidPublic } from './push.js';

const MAX_BODY = 64 * 1024;
const MAX_CMDS = 20, MAX_SUBS = 5;
// Only real push services may be called, so the relay cannot be used to send requests to arbitrary sites.
const PUSH_HOSTS = [/(^|\.)push\.apple\.com$/, /(^|\.)googleapis\.com$/, /(^|\.)push\.services\.mozilla\.com$/, /(^|\.)notify\.windows\.com$/];

const json = (obj, status = 200) => new Response(JSON.stringify(obj), { status, headers: { 'content-type': 'application/json', 'cache-control': 'no-store' } });
const sha256hex = async (s) => Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(s))), (b) => b.toString(16).padStart(2, '0')).join('');

export function validSubscription(s) {
  try {
    const u = new URL(s.endpoint);
    return u.protocol === 'https:' && PUSH_HOSTS.some((r) => r.test(u.hostname)) && typeof s.keys.p256dh === 'string' && typeof s.keys.auth === 'string' && s.keys.p256dh.length < 200 && s.keys.auth.length < 100;
  } catch { return false; }
}

export class Room {
  constructor(state, env) { this.storage = state.storage; this.env = env; this.fetchImpl = (...a) => fetch(...a); }

  async fetch(req) {
    const url = new URL(req.url), path = url.pathname, m = req.method;
    let body = {};
    if (m !== 'GET' && m !== 'DELETE' || req.headers.get('content-length')) {
      const text = await req.text();
      if (text.length > MAX_BODY) return json({ error: 'too large' }, 413);
      try { body = text ? JSON.parse(text) : {}; } catch { return json({ error: 'bad json' }, 400); }
    }
    const get = (k, d) => this.storage.get(k).then((v) => (v === undefined ? d : v));

    if (path === '/api/state' && m === 'PUT') {
      if (typeof body.blob !== 'string') return json({ error: 'blob' }, 400);
      await this.storage.put('state', { blob: body.blob, at: Date.now() });
      const cmds = await get('cmds', []);
      if (cmds.length) await this.storage.put('cmds', []);
      return json({ ok: true, muted: await get('muted', false), cmds });
    }
    if (path === '/api/state' && m === 'GET') {
      const st = await get('state', null);
      if (!st) return json({ error: 'unpaired' }, 404);
      return json({ blob: st.blob, at: st.at, muted: await get('muted', false) });
    }
    if (path === '/api/mute' && m === 'PUT') {
      await this.storage.put('muted', body.muted === true);
      return json({ ok: true, muted: body.muted === true });
    }
    if (path === '/api/command' && m === 'POST') {
      if (typeof body.blob !== 'string') return json({ error: 'blob' }, 400);
      const cmds = await get('cmds', []);
      cmds.push(body.blob); while (cmds.length > MAX_CMDS) cmds.shift();
      await this.storage.put('cmds', cmds);
      return json({ ok: true });
    }
    if (path === '/api/subscribe' && m === 'POST') {
      if (!validSubscription(body.subscription || {})) return json({ error: 'bad subscription' }, 400);
      const { endpoint, keys } = body.subscription;
      const subs = (await get('subs', [])).filter((s) => s.endpoint !== endpoint);
      subs.push({ endpoint, keys: { p256dh: keys.p256dh, auth: keys.auth } });
      while (subs.length > MAX_SUBS) subs.shift();
      await this.storage.put('subs', subs);
      return json({ ok: true, count: subs.length });
    }
    if (path === '/api/subscribe' && m === 'DELETE') {
      const subs = (await get('subs', [])).filter((s) => s.endpoint !== body.endpoint);
      await this.storage.put('subs', subs);
      return json({ ok: true, count: subs.length });
    }
    if ((path === '/api/alert' || path === '/api/ping') && m === 'POST') {
      const ping = path === '/api/ping';
      if (!ping && typeof body.blob !== 'string') return json({ error: 'blob' }, 400);
      if (!ping && await get('muted', false)) return json({ ok: true, sent: 0, muted: true });
      const payload = JSON.stringify(ping ? { test: true } : { b: body.blob });
      const subs = await get('subs', []);
      const keep = []; let sent = 0; const jwk = JSON.parse(this.env.VAPID_JWK); const subject = url.origin;
      for (const s of subs) {
        let status = 0;
        try { status = await sendPush(s, payload, jwk, subject, this.fetchImpl); } catch { status = 0; }
        if (status === 404 || status === 410) continue;   // the phone unsubscribed
        keep.push(s); if (status >= 200 && status < 300) sent++;
      }
      if (keep.length !== subs.length) await this.storage.put('subs', keep);
      return json({ ok: true, sent, subscribers: keep.length });
    }
    return json({ error: 'not found' }, 404);
  }
}

export default {
  async fetch(req, env) {
    const url = new URL(req.url);
    if (!url.pathname.startsWith('/api/')) return env.ASSETS ? env.ASSETS.fetch(req) : new Response('not found', { status: 404 });
    if (url.pathname === '/api/config') {
      try { return json({ vapid: vapidPublic(JSON.parse(env.VAPID_JWK)) }); } catch { return json({ error: 'VAPID_JWK is not set' }, 500); }
    }
    const m = /^Bearer ([0-9a-f]{64})$/.exec(req.headers.get('authorization') || '');
    if (!m) return json({ error: 'unauthorized' }, 401);
    const stub = env.ROOM.get(env.ROOM.idFromName(await sha256hex(m[1])));
    return stub.fetch(req);
  },
};
