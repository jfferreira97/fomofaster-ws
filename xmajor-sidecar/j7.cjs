// A second X feed beside the social tracker (J7Tracker's documented API, docs.j7tracker.io). Optional: without J7_REFRESH_FILE, or with
// J7 down, everything else runs as before. It only hands over events in the shape run.cjs already reads; run.cjs decides what is a repeat.
// J7_REFRESH_FILE holds the login's refresh token: J7 changes it at every use, so only one program may use it.
const fs = require('fs'), path = require('path');
const CORE = 'https://core.j7tracker.io', FEED = 'https://nyc.j7tracker.io';
const DIR = path.join(__dirname, 'data'), HELD_F = path.join(DIR, 'j7-accounts.json');
const FILE = process.env.J7_REFRESH_FILE || '';
const read = (f, d) => { try { return JSON.parse(fs.readFileSync(path.join(DIR, f), 'utf8')); } catch { return d; } };
const low = (l) => l.map(x => String(x.handle || x).toLowerCase().replace(/^@/, ''));
const zz = (ms) => new Promise(r => setTimeout(r, ms));
const save = (f, text) => { fs.writeFileSync(f + '.tmp', text); fs.renameSync(f + '.tmp', f); };

let jwt = null, socket = null, log = () => {};
const st = { on: false, since: Date.now(), upAt: 0, downAt: Date.now(), last: 0, posts: 0, login: null, accounts: null };

// ---------- login ----------
let refreshing = null;
function refresh() { return refreshing ||= refreshOnce().finally(() => { refreshing = null; }); }
async function refreshOnce() {
  const r = await fetch(CORE + '/api/auth/refresh', { method: 'POST', headers: { origin: 'https://j7tracker.io', 'x-j7-auth': '1', cookie: '__Host-j7_rt=' + fs.readFileSync(FILE, 'utf8').trim() }, signal: AbortSignal.timeout(15000) });
  const next = r.headers.getSetCookie().map(c => /^__Host-j7_rt=([^;]+)/.exec(c)).find(Boolean);
  if (next) save(FILE, next[1]);
  const j = await r.json().catch(() => ({}));
  if (!r.ok || !j.token) { const e = new Error('login ' + r.status + ' ' + (j.reason || j.error || '')); e.gone = r.status === 401; throw e; }
  jwt = j.token; st.login = null;
}
// true when logged in; a login that ended (401) is not tried again: only a person can log in
async function login() {
  triedAt = Date.now();
  try { await refresh(); return true; } catch (e) { st.login = { gone: !!e.gone, why: e.message }; log('j7', e.message); return false; } finally { fileAt = stamp(); }
}

// time to log in again: every 5 h; 5 min after a failure; for a login that ended, once somebody put a new one in the file
let triedAt = 0, fileAt = 0;
const stamp = () => { try { return fs.statSync(FILE).mtimeMs; } catch { return 0; } };
const due = () => st.login?.gone ? stamp() !== fileAt : Date.now() - triedAt > (st.login ? 5 * 60e3 : 5 * 3600e3);

// ---------- accounts: the fixed list and everything on our X lists, when J7 has them for free; an untracked one leaves here too ----------
const ours = () => {
  const out = new Set(low(read('max-bid.json', read('max-bid.last.json', []))));
  let files = []; try { files = fs.readdirSync(DIR).filter(f => /^axiom-subs(-\d+)?\.json$/.test(f)); } catch {}
  for (const f of files) for (const h of low(read(f, []))) out.add(h);
  for (const h of low(read('untracked.json', []))) out.delete(h);
  return out;
};
async function call(route, body) {
  const r = await fetch(CORE + route, { method: 'POST', headers: { authorization: 'Bearer ' + jwt, 'content-type': 'application/json' }, body: JSON.stringify(body), signal: AbortSignal.timeout(30000) });
  const j = await r.json().catch(() => null);
  if (!r.ok) { const e = new Error(route + ' ' + r.status + ' ' + ((j && (j.code || j.error)) || '')); e.status = r.status; throw e; }
  return j;
}
const held = () => ({ accounts: [], removed: [], ...read('j7-accounts.json', {}) });
async function remove(h) {
  if (!FILE || !jwt) return false;
  try { await call('/api/remove-account', { handle: h }); } catch (e) { if (e.status !== 404) throw e; }   // 404: J7 does not have it, nothing to remove
  const s = held(); s.accounts = s.accounts.filter(x => x !== h); if (!s.removed.includes(h)) s.removed.push(h); save(HELD_F, JSON.stringify(s));
  log('j7 removed @' + h); return true;
}
let mine = new Set(), syncedAt = 0, syncedKey = '', busy = false;
async function sync() {
  mine = ours();
  if (busy || !jwt) return;
  const gone = new Set(low(read('untracked.json', []))), s = held(), key = [...mine].sort().join();
  const drop = [...gone].filter(h => !s.removed.includes(h)).slice(0, 40);
  if (!drop.length && key === syncedKey && Date.now() - syncedAt < 6 * 3600e3) return;   // the pool changes: asked again every 6 h
  busy = true;
  try {
    for (const h of drop) { await remove(h); await zz(1000); }
    if (mine.size > 1 && (key !== syncedKey || Date.now() - syncedAt >= 6 * 3600e3)) {
      const j = await call('/api/accounts/available', { handles: [...mine] });
      const n = held(), back = new Set(mine); n.accounts = [...new Set([...n.accounts, ...low(j.addedHandles || [])])]; n.removed = n.removed.filter(h => !back.has(h)); save(HELD_F, JSON.stringify(n));
      syncedAt = Date.now(); syncedKey = key;
      log('j7 accounts: asked', mine.size, 'new', j.added || 0, 'held', n.accounts.length);
    }
    st.accounts = null;
  } catch (e) { st.accounts = e.message; log('j7 accounts', e.message); if (e.status === 401) await login(); if (e.status === 429) await zz(60e3); } finally { busy = false; }
}

// ---------- its events in our shape ----------
const text = (x) => String((x && typeof x === 'object' ? x.text : x) || '');
const link = (x) => String((x && typeof x === 'object' ? x.url : x) || '') || null;
const handle = (u) => String(u?.handle || '').toLowerCase();
const urlsIn = (t) => (String(t || '').match(/https?:\/\/[^\s)]+/g) || []).map(u => u.replace(/[.,;:!?'"”’…]+$/, ''));
const namesIn = (t) => [...new Set((String(t || '').match(/(?<![\w/])@(\w{1,15})/g) || []).map(h => h.slice(1).toLowerCase()))].map(h => ({ handle: h }));
function post(t) {
  const rt = t.type === 'RETWEET', body = rt ? '' : String(t.text || '');
  // a repost carries the original's text and author; its own words are none
  const sub = rt ? t.originalAuthor && { id: null, handle: t.originalAuthor.handle, text: t.text } : t.replyTo || t.quotedTweet;
  return { platform: 'twitter', id: String(t.id), kind: 'tweet', handle: handle(t.author), followers: t.author?.followersCount ?? null,
    payload: { tweet: { id: String(t.id), type: t.type, body: { text: body, urls: urlsIn(body), mentions: namesIn(body) }, subtweet: sub ? { id: sub.id, author: { handle: sub.handle }, body: { text: sub.text || '', urls: urlsIn(sub.text) } } : undefined } } };
}
function follow(f) {
  const g = f.following || {}, u = f.user || {};
  return { platform: 'twitter', id: 'j7-' + (f.id || handle(u) + '>' + handle(g)), kind: 'following_update', handle: handle(u), followers: u.metrics?.followers ?? null,
    payload: { following: { handle: handle(g), metrics: g.metrics, profile: { name: g.profile?.name || null, description: { text: text(g.profile?.description) }, url: { url: link(g.profile?.url) } } }, user: { profile: { description: { text: text(u.profile?.description) } } } } };
}

// ---------- the feed ----------
// onEvent(event, isOurs): isOurs is false for an account J7 brings that is not on our lists
async function start(opts) {
  log = opts.log; if (!FILE) { log('j7 off: no J7_REFRESH_FILE'); return false; }
  let io; try { ({ io } = require('socket.io-client')); } catch { st.on = true; st.login = { why: 'socket.io-client is not installed' }; log('j7 off: socket.io-client is not installed'); return false; }
  st.on = true; mine = ours();
  const give = (e) => {
    if (!e.handle || (e.kind === 'following_update' && !e.payload.following.handle)) return;
    st.last = Date.now(); st.posts++;
    Promise.resolve(opts.onEvent(e, mine.has(e.handle))).catch(x => log('j7 event', x.message));
  };
  const safe = (fn) => (x) => { try { fn(x); } catch (e) { log('j7 frame', e.message); } };
  while (!(await login())) while (!due()) await zz(15e3);
  socket = io(FEED, { transports: ['websocket'], auth: (cb) => cb({ token: jwt }) });
  socket.on('connect', () => { st.upAt = Date.now(); st.downAt = 0; log('j7 feed open'); socket.emit('user_connected', jwt); });
  socket.on('disconnect', (why) => { st.downAt ||= Date.now(); log('j7 feed closed', why); if (why === 'io server disconnect') setTimeout(() => socket.connect(), 10e3); });
  let errAt = 0; const refused = async (why) => { st.downAt ||= Date.now(); if (Date.now() - errAt < 60e3) return; errAt = Date.now(); log('j7 refused', why); if (/auth|token|jwt|unauth/i.test(why)) await login(); };
  socket.on('connect_error', (e) => refused(String(e && e.message))); socket.on('auth_error', (e) => refused('auth ' + (e && e.error)));
  socket.on('tweet', safe((t) => give(post(t)))); socket.on('tweet_update', safe((t) => give({ ...post(t), update: true })));
  socket.on('following_update', safe((f) => give(follow(f))));
  sync(); setInterval(() => sync().catch(() => {}), 60e3);
  setInterval(async () => { if (due() && await login() && !socket.connected) socket.connect(); }, 15e3);
  return true;
}
// what is wrong, in words for the owner's Telegram; empty when fine or switched off
function problems() {
  if (!st.on) return [];
  const rest = ': alerts go on through the other feed only';
  if (st.login?.gone) return ['J7 login ended, a person has to log in again (' + st.login.why + ')' + rest];
  if (st.login) return ['J7 login failing (' + st.login.why + ')' + rest];
  if (st.downAt && Date.now() - st.downAt > 10 * 60e3) return ['J7 feed down for ' + Math.round((Date.now() - st.downAt) / 60e3) + ' min' + rest];
  if (Date.now() - Math.max(st.last, st.upAt) > 20 * 60e3) return ['J7 feed open but silent for ' + Math.round((Date.now() - Math.max(st.last, st.upAt)) / 60e3) + ' min' + rest];
  if (st.accounts) return ['J7 account list not in step with ours (' + st.accounts + ')'];
  return [];
}
module.exports = { start, remove, problems, state: st, post, follow };
