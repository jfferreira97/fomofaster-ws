// Daily digest of the X Major alerts, no LLM: what came in, what alerted, what was skipped, what our traders cited from watched
// accounts that we did NOT alert on. Writes data/digest/<date>.json and prints {needsReview, file}.
// The review step (a scheduled task on the server) only starts Claude when needsReview is true, to keep usage low.
const { DatabaseSync } = require('node:sqlite');
const fs = require('fs');
const path = require('path');
const DIR = path.join(__dirname, 'data');
const LOG = path.join(__dirname, 'data', 'xmajor.log');
const HOURS = Number(process.argv[2] || 24);
const now = Date.now(), since = now - HOURS * 3600e3;
const jl = (f) => { try { return fs.readFileSync(path.join(DIR, f), 'utf8').split(/\r?\n/).filter(Boolean).map(l => { try { return JSON.parse(l); } catch { return null; } }).filter(Boolean); } catch { return []; } };
const rd = (f, d) => { try { return JSON.parse(fs.readFileSync(path.join(DIR, f), 'utf8')); } catch { return d; } };

const subs1 = new Set(rd('axiom-subs.json', [])), subs2 = new Set(rd('axiom-subs-9335.json', []));
const allTweets = jl('tweets.jsonl');
const tweets = allTweets.filter(t => t.arrivedMs > since);
const byId = new Map(tweets.map(t => [t.id, t]));
const signals = jl('signals.jsonl').filter(s => s.at > since);
const alerts = signals.filter(s => s.alert);

// log lines of the window: skips by reason, health problems, errors
const skips = {}, problems = [], errors = {};
try {
  const day = new Date(since).toISOString().slice(11, 19);
  const lines = fs.readFileSync(LOG, 'utf8').split(/\r?\n/).slice(-60000);
  for (const l of lines) {
    let m;
    if ((m = /^\S+ skip (not-owned|\S+)/.exec(l))) skips[m[1]] = (skips[m[1]] || 0) + 1;
    if (/PROBLEMS/.test(l)) problems.push(l.slice(0, 300));
    if ((m = /(err|failed|disconnected)[^\n]{0,60}/i.exec(l)) && !/skip/.test(l)) { const k = m[0].slice(0, 60); errors[k] = (errors[k] || 0) + 1; }
  }
  void day;
} catch {}

// misses: posts by watched accounts that our traders cited (callouts / theses) in the window, with no alert on that post
const LINK = /(?:x|twitter)\.com\/([A-Za-z0-9_]{1,15})\/status\/(\d{10,22})/g;
const db = new DatabaseSync(path.join(__dirname, '..', 'telegram-bot', 'TelegramBot', 'fomofaster_ws.db'), { readOnly: true });
const sinceSql = new Date(since).toISOString().replace('T', ' ').slice(0, 19);
const cited = new Map(); // tweetId -> {handle, traders:Set, tokens:Set}
const add = (h, id, who, tok) => { const k = id; const o = cited.get(k) || { handle: h.toLowerCase(), id, traders: new Set(), tokens: new Set() }; o.traders.add(who); if (tok) o.tokens.add(tok); cited.set(k, o); };
for (const r of db.prepare("select lower(ActorHandle) a, RawJson j, CoinMint t from PumpEvents where Kind='callout' and CreatedAt > ?").iterate(sinceSql)) for (const m of r.j.matchAll(LINK)) add(m[1], m[2], r.a, r.t);
for (const r of db.prepare("select lower(UserHandle) a, json_extract(RawJson,'$.comment.comment') j, TokenAddress t from WsEvents where Type='thesis' and CreatedAt > ?").iterate(sinceSql)) for (const m of String(r.j).matchAll(LINK)) add(m[1], m[2], r.a, r.t);
const alertedTweets = new Set(alerts.map(s => s.tweetId).filter(Boolean));
const signalTweets = new Set(signals.map(s => s.tweetId).filter(Boolean));
const misses = [];
let citedWatched = 0, citedUnwatched = 0;
for (const o of cited.values()) {
  const watched = subs1.has(o.handle) || subs2.has(o.handle);
  if (!watched) { citedUnwatched++; continue; }
  citedWatched++;
  if (alertedTweets.has(o.id)) continue;
  const t = byId.get(o.id);
  // only posts made while we were already watching: the post is in the window and we had another post of that account before it
  const postMs = Number((BigInt(o.id) >> 22n) + 1288834974657n);
  if (postMs < since) continue;
  if (!t && !allTweets.some(x => x.handle === o.handle && x.arrivedMs < postMs)) continue;
  misses.push({ handle: o.handle, tweet: `https://x.com/${o.handle}/status/${o.id}`, traders: o.traders.size, tokens: [...o.tokens].slice(0, 3),
    stage: !t ? 'post never reached us (tracker / list)' : signalTweets.has(o.id) ? 'signal but not alert-worthy (gates)' : 'post received, no project found (resolver)',
    text: t ? String(t.text || '').slice(0, 200) : null });
}

const digest = {
  at: new Date().toISOString(), hours: HOURS,
  posts: { total: tweets.length, account1: tweets.filter(t => subs1.has(t.handle)).length, account2: tweets.filter(t => subs2.has(t.handle) && !subs1.has(t.handle)).length },
  signals: signals.length, byKind: signals.reduce((a, s) => (a[s.how] = (a[s.how] || 0) + 1, a), {}),
  alerts: alerts.map(s => ({ who: s.who, how: s.how, target: s.target, symbol: s.symbol, chain: s.chain, address: s.address, mcAtAlert: s.start?.mc, why: s.why, evidence: s.evidence, post: s.tweetId ? `https://x.com/${s.who}/status/${s.tweetId}` : null })),
  skips, problems: problems.slice(-20), errors,
  citedByTraders: { watched: citedWatched, unwatched: citedUnwatched }, misses: misses.sort((a, b) => b.traders - a.traders).slice(0, 40),
};

digest.needsReview = digest.alerts.length > 0 || digest.misses.length > 0 || digest.problems.length > 0 || digest.posts.account1 === 0 || digest.posts.account2 === 0;
const out = path.join(DIR, 'digest'); fs.mkdirSync(out, { recursive: true });
const file = path.join(out, new Date().toISOString().slice(0, 10) + '.json');
fs.writeFileSync(file, JSON.stringify(digest, null, 1));
console.log(JSON.stringify({ needsReview: digest.needsReview, file, alerts: digest.alerts.length, misses: digest.misses.length, problems: digest.problems.length, posts: digest.posts }));
