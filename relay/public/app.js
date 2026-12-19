// Claude Sessions phone app. Everything shown comes from one encrypted snapshot the PC uploads; this page decrypts it here.
(function () {
  const C = self.CSCrypto;
  const $ = (id) => document.getElementById(id);
  const POLL_MS = 5000, STALE_MS = 90000;
  let keys = null, secret = null, snap = null, at = 0, muted = false, openKey = null, projKey = null, reg = null;
  const overrides = {};   // project picked on the phone, shown until the PC's snapshot catches up
  let parkedOpen = localStorage.getItem('parkedOpen') === '1';

  // ---- tiny key-value store the service worker can read too ----
  const idb = () => new Promise((res, rej) => { const r = indexedDB.open('claude-sessions', 1); r.onupgradeneeded = () => r.result.createObjectStore('kv'); r.onsuccess = () => res(r.result); r.onerror = () => rej(r.error); });
  const kv = async (mode, fn) => { const db = await idb(); return new Promise((res, rej) => { const q = fn(db.transaction('kv', mode).objectStore('kv')); q.onsuccess = () => res(q.result); q.onerror = () => rej(q.error); }); };
  const kvGet = (k) => kv('readonly', (s) => s.get(k));
  const kvSet = (k, v) => kv('readwrite', (s) => s.put(v, k));
  const kvDel = (k) => kv('readwrite', (s) => s.delete(k));

  async function api(method, path, body) {
    const r = await fetch(path, { method, headers: { authorization: 'Bearer ' + keys.token, 'content-type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body), cache: 'no-store' });
    let data = {}; try { data = await r.json(); } catch (e) {}
    return { status: r.status, data };
  }

  function h(tag, attrs, ...kids) {
    const e = document.createElement(tag);
    for (const k in attrs || {}) { if (k === 'class') e.className = attrs[k]; else if (k.startsWith('on')) e.addEventListener(k.slice(2), attrs[k]); else e.setAttribute(k, attrs[k]); }
    for (const kid of kids) if (kid != null) e.append(kid.nodeType ? kid : document.createTextNode(kid));
    return e;
  }

  // same wording as the PC card
  function ago(since) {
    if (!since) return '';
    let s = Math.max(0, (Date.now() - since) / 1000);
    if (s < 60) return Math.floor(s) + ' s';
    if (s < 3600) return Math.floor(s / 60) + ' min';
    if (s < 86400) { const hh = Math.floor(s / 3600), m = Math.floor(s % 3600 / 60); return m === 0 || hh >= 10 ? hh + ' h' : hh + ' h ' + m + ' min'; }
    return Math.floor(s / 86400) + ' d';
  }
  const safeLink = (u) => { try { const x = new URL(u); return x.protocol === 'https:' && x.hostname === 'claude.ai' ? x.href : null; } catch (e) { return null; } };

  // ---- drawing ----
  function row(s) {
    const needs = s.kind === 'needs', project = overrides[s.k] ? overrides[s.k].name : s.project;
    const l2 = h('div', { class: 'l2' }, project || 'No project');
    if (needs) { l2.append(' · '); l2.append(h('span', { class: 'why' }, s.reason || 'Needs you')); }
    const acts = h('div', { class: 'acts' }, h('button', { onclick: (e) => { e.stopPropagation(); openProject(s); } }, 'Set project'));
    const link = s.link && safeLink(s.link);
    if (link) acts.append(h('a', { href: link, target: '_blank', rel: 'noopener' }, 'Open in Claude'));
    const r = h('div', { class: 'row' + (needs ? ' needs' : '') + (openKey === s.k ? ' open' : ''), onclick: () => { openKey = openKey === s.k ? null : s.k; render(); } },
      h('div', { class: 'l1' }, h('div', { class: 'title' }, s.title || 'Session'), h('div', { class: 'time' }, ago(s.since))), l2, acts);
    return r;
  }

  function section(list, name, cls, items, fold) {
    if (!items.length && !fold) return;
    const head = h('div', { class: 'sec ' + cls + (fold ? ' fold' : ''), onclick: fold ? () => { parkedOpen = !parkedOpen; localStorage.setItem('parkedOpen', parkedOpen ? '1' : '0'); render(); } : null },
      (fold ? (parkedOpen ? '▾ ' : '▸ ') : '') + name, h('span', { class: 'n' }, String(items.length)));
    list.append(head);
    if (!fold || parkedOpen) for (const s of items) list.append(row(s));
  }

  function render() {
    const list = $('list'); list.replaceChildren();
    const banner = $('banner');
    const msgs = [];
    if (!snap) msgs.push(at === -1 ? 'Waiting for your PC. On the PC, start Sessions.exe with relay.json beside it.' : 'Loading…');
    else if (Date.now() - at > STALE_MS) msgs.push('Your PC has not reported for ' + ago(at) + '. Showing what it last sent.');
    if (snap && snap.bigOk === false) msgs.push('Parked sessions could not be read on the PC.');
    banner.textContent = msgs.join(' '); banner.classList.toggle('hide', msgs.length === 0);
    if (!snap) { $('summary').textContent = '…'; return; }
    const by = (k) => snap.sessions.filter((s) => s.kind === k);
    const needs = by('needs'), working = by('working'), done = by('done'), parked = by('parked');
    const parts = []; if (needs.length) parts.push(needs.length + (needs.length === 1 ? ' needs you' : ' need you')); if (working.length) parts.push(working.length + ' working');
    $('summary').textContent = parts.length ? parts.join('  ·  ') : 'All quiet';
    document.title = needs.length ? '(' + needs.length + ') Claude Sessions' : 'Claude Sessions';
    section(list, 'Needs you', 'needs', needs); section(list, 'Working', '', working); section(list, 'Done', '', done);
    if (parked.length) section(list, 'Parked', '', parked, true);
    if (!snap.sessions.length) list.append(h('div', { class: 'empty' }, 'No sessions right now.'));
  }

  // ---- data ----
  async function refresh() {
    if (!keys) return;
    try {
      const r = await api('GET', '/api/state');
      if (r.status === 404) { at = -1; snap = null; }
      else if (r.status === 200) {
        snap = await C.decrypt(keys, r.data.blob); at = r.data.at; muted = !!r.data.muted; $('mute').checked = muted;
        for (const k in overrides) { const s = snap.sessions.find((x) => x.k === k); if ((s && s.project === overrides[k].name) || Date.now() - overrides[k].t > 60000) delete overrides[k]; }
      }
    } catch (e) { /* offline or a snapshot that does not verify: keep what is on screen */ }
    render();
  }

  // ---- project sheet ----
  function openProject(s) {
    projKey = s.k; $('projtitle').textContent = s.title || 'Session'; $('projnew').value = '';
    const chips = $('chips'); chips.replaceChildren();
    for (const name of (snap.projects || [])) chips.append(h('button', { class: s.project === name ? 'on' : '', onclick: () => saveProject(name) }, name));
    $('projsheet').classList.add('show');
  }
  async function saveProject(name) {
    name = (name || '').trim().slice(0, 40);
    $('projsheet').classList.remove('show');
    overrides[projKey] = { name: name || 'No project', t: Date.now() };
    render();
    await api('POST', '/api/command', { blob: await C.encrypt(keys, { k: projKey, project: name, ts: Date.now() }) });
  }

  // ---- settings and push ----
  const standalone = () => window.navigator.standalone === true || matchMedia('(display-mode: standalone)').matches;
  async function pushState() {
    let text = 'Off';
    if (!('PushManager' in window)) text = 'Not available here. Add the app to the Home Screen first.';
    else if (Notification.permission === 'denied') text = 'Blocked in iPhone Settings → Notifications → Sessions';
    else if (reg && await reg.pushManager.getSubscription()) text = 'On';
    $('pushstate').textContent = text;
  }
  async function enablePush() {
    const say = (t) => { $('setmsg').textContent = t; };
    say('');
    if (!standalone()) return say('Open this from the Home Screen icon first (Share → Add to Home Screen), then turn alerts on there.');
    try {
      const perm = await Notification.requestPermission();
      if (perm !== 'granted') return say('Permission was not given.');
      const cfg = await (await fetch('/api/config')).json();
      if (!cfg.vapid) return say('The relay is missing its push key (VAPID_JWK). See the README setup.');
      const sub = (await reg.pushManager.getSubscription()) || await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: C.fromB64u(cfg.vapid) });
      const r = await api('POST', '/api/subscribe', { subscription: sub.toJSON() });
      say(r.status === 200 ? 'Alerts are on.' : 'The relay refused this phone (' + r.status + ').');
    } catch (e) { say('Could not turn alerts on: ' + e.message); }
    pushState();
  }

  async function start() {
    secret = await kvGet('secret');
    if (!secret) { $('pair').classList.remove('hide'); $('appview').classList.add('hide'); return; }
    keys = await C.deriveKeys(secret);
    $('pair').classList.add('hide'); $('appview').classList.remove('hide');
    refresh(); pushState();
  }

  $('paste').onclick = async () => { try { $('code').value = (await navigator.clipboard.readText()).trim(); } catch (e) { $('pairmsg').textContent = 'Paste by pressing and holding in the box.'; } };
  $('connect').onclick = async () => {
    const code = $('code').value.trim();
    if (!C.validSecret(code)) return ($('pairmsg').textContent = 'That is not a pairing code (it is 43 letters and digits).');
    await kvSet('secret', code); $('pairmsg').textContent = ''; $('code').value = ''; start();
  };
  $('gear').onclick = () => { $('setmsg').textContent = ''; pushState(); $('setsheet').classList.add('show'); };
  $('setclose').onclick = () => $('setsheet').classList.remove('show');
  $('mute').onchange = async () => { const r = await api('PUT', '/api/mute', { muted: $('mute').checked }); if (r.status !== 200) $('mute').checked = muted; else muted = $('mute').checked; };
  $('pushbtn').onclick = enablePush;
  $('testbtn').onclick = async () => { const r = await api('POST', '/api/ping', {}); $('setmsg').textContent = r.status === 200 && r.data.sent ? 'Sent. It should arrive in a few seconds.' : 'Nothing sent: turn alerts on first.'; };
  $('unpair').onclick = async () => {
    try { const sub = reg && await reg.pushManager.getSubscription(); if (sub) { await api('DELETE', '/api/subscribe', { endpoint: sub.endpoint }); await sub.unsubscribe(); } } catch (e) {}
    await kvDel('secret'); keys = null; snap = null; $('setsheet').classList.remove('show'); start();
  };
  $('projcancel').onclick = () => $('projsheet').classList.remove('show');
  $('projclear').onclick = () => saveProject('');
  $('projsave').onclick = () => { const v = $('projnew').value.trim(); if (v) saveProject(v); };
  for (const id of ['projsheet', 'setsheet']) $(id).addEventListener('click', (e) => { if (e.target === $(id)) $(id).classList.remove('show'); });

  setInterval(() => { if (!document.hidden) refresh(); }, POLL_MS);
  document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });
  if ('serviceWorker' in navigator) navigator.serviceWorker.register('sw.js').then((r) => { reg = r; return navigator.serviceWorker.ready; }).then((r) => { reg = r; pushState(); }).catch(() => {});
  start();
})();
