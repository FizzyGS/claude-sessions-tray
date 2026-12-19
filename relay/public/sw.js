// Service worker: shows a notification for every push (iOS requires one), opening the alert with the key stored on this phone.
importScripts('crypto.js');

function idb() {
  return new Promise((res, rej) => { const r = indexedDB.open('claude-sessions', 1); r.onupgradeneeded = () => r.result.createObjectStore('kv'); r.onsuccess = () => res(r.result); r.onerror = () => rej(r.error); });
}
async function kvGet(k) { const db = await idb(); return new Promise((res, rej) => { const q = db.transaction('kv').objectStore('kv').get(k); q.onsuccess = () => res(q.result); q.onerror = () => rej(q.error); }); }

async function describe(data) {
  let msg = { title: 'Claude Sessions', body: 'Something changed. Open the app.', tag: 'cs' };
  try {
    if (data && data.test) return { title: 'Claude Sessions', body: 'Test alert: this phone is set up.', tag: 'cs-test' };
    const secret = await kvGet('secret');
    const a = await CSCrypto.decrypt(await CSCrypto.deriveKeys(secret), data.b);
    const where = a.project ? ' · ' + a.project : '';
    if (a.k === 'needs') msg = { title: a.title || 'Claude needs you', body: (a.reason || 'Needs you') + where, tag: 'needs-' + a.key };
    else msg = { title: a.title || 'Claude', body: 'Done' + where, tag: 'done-' + a.key };
  } catch (e) { /* no key or unreadable: keep the generic text */ }
  return msg;
}

self.addEventListener('push', (e) => {
  e.waitUntil((async () => {
    let data = {}; try { data = e.data.json(); } catch (x) {}
    const m = await describe(data);
    await self.registration.showNotification(m.title, { body: m.body, tag: m.tag, renotify: true, icon: 'icon-192.png' });
  })());
});

self.addEventListener('notificationclick', (e) => {
  e.notification.close();
  e.waitUntil((async () => {
    const all = await clients.matchAll({ type: 'window', includeUncontrolled: true });
    for (const c of all) { if ('focus' in c) return c.focus(); }
    return clients.openWindow('./');
  })());
});

// App shell: network first, cached copy when offline.
const SHELL = ['./', 'index.html', 'app.js', 'crypto.js', 'manifest.webmanifest', 'icon-192.png'];
self.addEventListener('install', (e) => { e.waitUntil(caches.open('shell-v1').then((c) => c.addAll(SHELL)).then(() => self.skipWaiting())); });
self.addEventListener('activate', (e) => { e.waitUntil(clients.claim()); });
self.addEventListener('fetch', (e) => {
  const u = new URL(e.request.url);
  if (e.request.method !== 'GET' || u.origin !== location.origin || u.pathname.startsWith('/api/')) return;
  e.respondWith(fetch(e.request).then((r) => { const copy = r.clone(); caches.open('shell-v1').then((c) => c.put(e.request, copy)); return r; }).catch(() => caches.match(e.request)));
});
