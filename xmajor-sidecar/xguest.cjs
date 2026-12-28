// X as a logged-out guest (rettiwt-api), without its waits. For every read the library asks for a new guest pass, loads a page of
// x.com to sign the request, and only then asks: three round trips, ~380 ms. Here a few passes and the signing key are kept ready
// and the connection stays open, so a read is one round trip, ~110 ms. When that fails, the library's own way is tried once.
const https = require('https');
const OUT = require('./outage.cjs');
const PASSES = 3, PASS_MS = 45 * 60e3, KEY_MS = 30 * 60e3;
let fast = null, slow = null, key = null, keyAt = 0, keyRun = null, turn = 0, filling = null, failedAt = 0;
let passes = []; // { cred, at, tired }

const usable = () => passes.filter(p => !p.tired && Date.now() - p.at < PASS_MS);
function make() {
  const { Rettiwt } = require('rettiwt-api');
  slow = new Rettiwt({ timeout: 10000 }); fast = new Rettiwt({ timeout: 2500 });
  const web = fast.user.config.instance;
  web.defaults.httpsAgent = new https.Agent({ keepAlive: true, maxSockets: 24, noDelay: true });
  // a pass has so many questions per kind of read and 15 min: put aside before it runs out
  const look = (r) => {
    const t = String(r?.config?.headers?.['x-guest-token'] || ''), left = Number(r?.headers?.['x-rate-limit-remaining'] ?? NaN);
    const p = t && passes.find(x => String(x.cred.guestToken) === t);
    if (p && (left < 8 || [401, 403, 429].includes(r.status))) { p.tired = true; fill(); }
  };
  web.interceptors.response.use(r => { look(r); return r; }, e => { look(e.response); throw e; });
  for (const s of [fast.user, fast.tweet]) {
    s._getCredential = async () => { const l = usable(); if (!l.length) throw new Error('no guest pass'); return l[turn++ % l.length].cred; };
    s._getTransactionHeader = async (method, url) => (key ? { 'x-client-transaction-id': await key.generateTransactionId(method.toUpperCase(), new URL(url).pathname) } : {});
  }
}
// new passes and a new signing key come in the background; nobody waits for them
function fill() {
  if (Date.now() - failedAt < 30e3) return filling;
  return filling ||= (async () => {
    passes = usable();
    while (usable().length < PASSES) passes.push({ cred: await slow.user._getCredential(), at: Date.now(), tired: false });
  })().catch(() => { failedAt = Date.now(); }).finally(() => { filling = null; });
}
function sign() {
  return keyRun ||= (async () => {
    const { ClientTransaction } = require('x-client-transaction-id');
    key = await ClientTransaction.create(await slow.user._handleXMigration()); keyAt = Date.now();
  })().catch(() => {}).finally(() => { keyRun = null; });
}
let timer = null;
function start() {
  if (!fast) make();
  if (!timer) { timer = setInterval(() => { if (usable().length < PASSES || passes.some(p => Date.now() - p.at > PASS_MS - 120e3)) { for (const p of passes) if (Date.now() - p.at > PASS_MS - 120e3) p.tired = true; fill(); } if (Date.now() - keyAt > KEY_MS) sign(); }, 20e3); timer.unref(); }
  return Promise.all([fill(), key ? null : sign()]);
}
const st = { fast: 0, slow: 0 };
async function ask(kind, name, args) {
  if (!fast) start();
  if (usable().length) {
    try { const v = await fast[kind][name](...args); st.fast++; OUT.ok('x'); return v; } catch {}
  } else fill();
  st.slow++;
  // an account or a post that is gone is an empty answer, not an error
  try { const v = await slow[kind][name](...args); OUT.ok('x'); return v; } catch (e) { OUT.fail('x', e); throw e; }
}
const details = (h) => ask('user', 'details', [h]);
const timeline = (id, n) => ask('user', 'timeline', [id, n]);
const tweet = (id) => ask('tweet', 'details', [String(id)]);
module.exports = { start, details, timeline, tweet, stats: st };
