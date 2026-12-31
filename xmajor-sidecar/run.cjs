// VIP interactions with EXISTING projects. Sources: Axiom social tracker (a tab in each of two Chromes) and, when set up, J7's
// feed (j7.cjs): whichever brings an interaction first is used, the other's copy only adds what the first one lacked.
// Signal = a watched account points at a project that already trades: its CA, its X account (reply / quote /
// RT / mention / follow), or its website. Coins minted off the post don't count (age gate).
// Writes data/{tweets,events,signals}.jsonl. Read-only: never trades, never posts.
const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');
const R = require('./resolve.cjs');
const J7 = require('./j7.cjs');
const OUT = require('./outage.cjs');

const DIR = path.join(__dirname, 'data');
fs.mkdirSync(DIR, { recursive: true });
const append = (f, o) => fs.appendFileSync(path.join(DIR, f), JSON.stringify(o) + '\n');
const log = (...a) => console.log(new Date().toISOString().slice(11, 19), ...a);
const idMs = (id) => { try { return Number((BigInt(id) >> 22n) + 1288834974657n); } catch { return null; } };

// bots that post CAs of whatever already moves (scanners) or of what they launch (bankrbot): never alert on them.
// Auto-detected hourly from the last 24h: >=15 posts with a CA and >=70% of all posts carrying one. Kept in scanners.json
// (rotate.cjs drops them from the Axiom list first and never adds them back).
const SCANNERS = new Set(['arctokenscan', 'chainphantomhq', 'pumpscout555', 'peepradars', 'bankrbot']);
const SCAN_F = path.join(path.join(__dirname, 'data'), 'scanners.json');
try { for (const h of JSON.parse(fs.readFileSync(SCAN_F, 'utf8'))) SCANNERS.add(h); } catch {}
function detectScanners() {
  const by = {}; const now = Date.now();
  try {
    for (const l of fs.readFileSync(path.join(__dirname, 'data', 'tweets.jsonl'), 'utf8').split(/\r?\n/)) {
      if (!l) continue; let t; try { t = JSON.parse(l); } catch { continue; }
      if (now - t.arrivedMs > 86400e3) continue;
      const b = by[t.handle] = by[t.handle] || { n: 0, ca: 0 }; b.n++;
      if (/\b[1-9A-HJ-NP-Za-km-z]{32,44}\b|\b0x[a-fA-F0-9]{40}\b/.test(t.text || '')) b.ca++;
    }
  } catch {}
  for (const [h, b] of Object.entries(by)) if (b.ca >= 15 && b.ca / b.n >= 0.7 && !SCANNERS.has(h)) { SCANNERS.add(h); log('scanner detected @' + h, b.ca + '/' + b.n); }
  fs.writeFileSync(SCAN_F, JSON.stringify([...SCANNERS]));
}
// a CA the VIP writes himself counts even if the coin is new (that IS the call); links to a project need it to be real
const snap = (p) => ({ mc: Math.round(p.marketCap || p.fdv || 0), liq: Math.round(p.liquidity?.usd || 0), vol1h: Math.round(p.volume?.h1 || 0), ageMin: p.pairCreatedAt ? Math.round((Date.now() - p.pairCreatedAt) / 60e3) : null });

let idx = R.loadIndex();
setInterval(() => { idx = R.loadIndex(); }, 10 * 60e3);
setInterval(() => { require('./tabs.cjs').sweep().catch(() => {}); }, 10 * 60e3);   // tabs left by killed helper scripts

// ---------- what reaches a human ----------
// only big accounts (>=50k followers, or proven in our data with >=10k), no RTs, no majors (>$20M or no mc),
// one alert per token per 6h. Everything else stays in signals.jsonl for later study.
const FOL_F = path.join(DIR, 'followers.json');
const followers = (() => { try { return JSON.parse(fs.readFileSync(FOL_F, 'utf8')); } catch { return {}; } })();
const proven = new Set(JSON.parse(fs.readFileSync(path.join(DIR, 'vip-watchlist.json'), 'utf8')).filter(a => (a.tokens || a.ourTokens || 0) >= 3).map(a => a.handle.toLowerCase()));
// X profile via Axiom's own preview endpoint, fetched inside the vipwatch tab (fxtwitter 404s most handles now)
let axPage = null;
const pages = {}; // Axiom tab per account port, for social-tracker calls (untrack)
// health counters for the 30-min self check (no Claude, no cost): it only writes to the owner when something is broken
const health = { profOk: 0, profFail: 0, tweets: 0, dexFail: 0, dexOk: 0 };
const profCache = new Map(), profPending = new Map();
async function xProfile(h, bg = false) {
  h = String(h).replace(/^@/, '').toLowerCase();
  const hit = profCache.get(h); if (hit && Date.now() - hit.at < 6 * 3600e3) return hit.u;
  if (profPending.has(h)) return profPending.get(h);
  const pr = xProfileFetch(h, bg).finally(() => profPending.delete(h));
  profPending.set(h, pr);
  return pr;
}
// the followed account's profile comes with the follow itself: kept for the minute it is needed
const given = new Map();
function keepGiven(h, prof) { given.set(h, prof); if (prof.followers != null) profCache.set(h, { at: Date.now(), u: prof }); setTimeout(() => { if (given.get(h) === prof) given.delete(h); }, 60e3).unref(); }
async function trackerProfile(h) {
  try { return await axPage.evaluate(async (h) => { const r = await fetch('https://api.axiom.trade/wo/twitter-user-info-v2?twitterHandle=' + encodeURIComponent(h) + '&v=2', { credentials: 'include', signal: AbortSignal.timeout(6000) }); return r.ok ? r.json() : null; }, h); } catch { return null; }
}
// asked of X itself and of the tracker at once: the first good answer is used
async function xProfileFetch(h, bg) {
  const g = !bg && given.get(h); if (g && g.followers != null) { profCache.set(h, { at: Date.now(), u: g }); return g; }
  let u = bg ? await trackerProfile(h) : await new Promise((ok) => {
    const l = [R.xUser(h).catch(() => null), trackerProfile(h)]; let left = l.length;
    for (const p of l) p.then(v => { left--; if (v && v.userName) ok(v); else if (!left) ok(null); });
  });
  if (!u || !u.userName) { try { const f = (await (await fetch('https://api.fxtwitter.com/' + h, { headers: { 'user-agent': 'Mozilla/5.0' }, signal: AbortSignal.timeout(5000) })).json()).user; if (f) u = { userName: f.screen_name, followers: f.followers, description: [f.description, f.website?.url].join(' ') }; } catch {} }
  if (u && u.userName) { profCache.set(h, { at: Date.now(), u }); if (!bg) health.profOk++; return u; }
  if (!bg) { health.profFail++; log('profile lookup failed @' + h); }
  return null;
}
R.setProfileFn(xProfile);
// live DexScreener search costs rate budget: only for accounts that could alert (same bar as alertWorthy)
let supCache = { at: 0, m: {} };
// Major-account bar (30k followers alone
// lets in paid callers and projects' own accounts). Reach that the trenches actually watch:
//   the fixed list (fixed.json); an account whose posts moved existing tokens at least twice (movers*.json);
//   30k+ followers AND 1000+ Axiom traders tracking it; 100k+ followers AND 400+ trackers; or 500k+ followers.
// On the 38 alerts of 2026-12-14/15 this keeps toly, solana, jessepollak, degeneratenews, whaleinsider and drops every
// account the owner untracked by hand.
const { fixedAccounts } = require('./fixed-list.cjs');
function vipWhy(h, f = followers[h] || 0, known = null) {   // known: the movers already read, when asked about every account at once
  if (Date.now() - supCache.at > 600e3) { try { supCache = { at: Date.now(), m: JSON.parse(fs.readFileSync(path.join(DIR, 'axiom-support.json'), 'utf8')) }; } catch { supCache.at = Date.now(); } }
  const tr = supCache.m[h] || 0;
  const must = fixedAccounts() || [];
  let movers = known || {};
  if (!known) {
    try { movers = JSON.parse(fs.readFileSync(path.join(DIR, 'movers.json'), 'utf8')); } catch {}
    try { movers = { ...JSON.parse(fs.readFileSync(path.join(DIR, 'movers-live.json'), 'utf8')), ...movers }; } catch {}
  }
  // must-watch-notes.json: who the account is ("President @ Solana Foundation · via Grok"), shown in the admin copy only
  if (must.includes(h)) { try { const n = JSON.parse(fs.readFileSync(path.join(DIR, 'must-watch-notes.json'), 'utf8'))[h]; if (n) return n; } catch {} return 'fixed account'; }
  if (movers[h] && movers[h].events >= 2) return 'moved ' + movers[h].events + ' tokens before';
  if (f >= 500000) return 'mega account';
  if (f >= 100000 && tr >= 400) return 'big, tracked by ' + tr + ' Axiom traders';
  if (f >= 30000 && tr >= 1000) return 'tracked by ' + tr + ' Axiom traders';
  return null;
}
const relevant = (h) => !!vipWhy(h);
// The account IS the project, or works on it: a project account linking its own site, a builder ("building @x")
// reposting @x, a launchpad answering a coin it launched.
const an = (x) => String(x || '').toLowerCase().replace(/[^a-z0-9]/g, '');
async function selfLinked(s) {
  const p = await xProfile(s.who); if (!p) return null;
  const bio = String((p.description || '') + ' ' + (p.bioDescription || '')).toLowerCase();
  const t = String(s.target || '').replace(/^@/, '').toLowerCase();
  const isSite = s.how === 'website';
  const tHandle = !isSite && /^\w{1,15}$/.test(t) ? t : '';
  const sym = an(s.symbol), name = an(s.name), me = an(s.who), myName = an(p.name);
  const word = (x) => new RegExp('(^|[^a-z0-9_])' + x + '($|[^a-z0-9_])');
  if (tHandle && word('@' + tHandle).test(bio)) return 'its bio names @' + tHandle;
  if (s.address && bio.includes(s.address.toLowerCase())) return 'its bio has the CA';
  if (sym.length >= 3 && word('\\$' + sym).test(bio)) return 'its bio shows $' + s.symbol;
  const dom = isSite ? an(t.split('.').slice(0, -1).join('')) : '';
  // a site under the VIP's own project domain: an account whose bio says it builds a project, linking that project's own subdomain
  if (isSite) {
    const labels = t.replace(/^https?:\/\//, '').split('/')[0].split('.').slice(0, -1).map(an).filter(l => l.length >= 4);
    const bioTags = (bio.match(/@\w{1,15}/g) || []).map(an).concat((bio.match(/[a-z0-9-]+\.[a-z]{2,}/g) || []).map(d => an(d.split('.')[0])));
    const hit = labels.find(l => bioTags.includes(l));
    if (hit) return 'the site is under its own project (' + hit + ')';
  }
  const own = [name.length >= 4 && name, sym.length >= 4 && sym, dom.length >= 4 && dom].filter(Boolean);
  if (own.some(k => me.includes(k) || (myName.length >= 4 && (myName.includes(k) || k.includes(myName))))) return "it is the project's own account";
  // the project's account names the VIP in its bio (team, founder, launchpad)
  // only as its maker ("by @x", "founder @x", "team @x"), not as the chain it runs on ("… on @solana")
  if (tHandle) {
    const q = await xProfile(tHandle);
    const qb = q ? String((q.description || '') + ' ' + (q.bioDescription || '')).toLowerCase() : '';
    const maker = new RegExp('(by|founder|founded|creator|created|ceo|cto|dev|developer|team|built|made|from|backed|incubated|part of|a)\\W{1,4}@' + s.who + '($|[^a-z0-9_])');
    if (maker.test(qb)) return '@' + tHandle + "'s bio says it is made by @" + s.who;
    // a coin that only borrows a big real account (a VIP follows a big AI lab's account, a coin lists that same account): the
    // VIP's move is about that account, not about the coin
    const qn = an(tHandle) + ' ' + an(q && q.name);
    const ties = [name.length >= 3 && name, sym.length >= 3 && sym].filter(Boolean).some(k => qn.includes(k));
    if (q && q.followers >= 200000 && !ties) return 'the coin only borrows @' + tHandle + ' (' + Math.round(q.followers / 1000) + 'k followers)';
  }
  return null;
}
// fill the follower counts of every watched account in the background (one Axiom profile lookup every 3 s)
setInterval(async () => {
  if (!axPage) return;
  let subs = [];
  for (const f of ['axiom-subs.json', 'axiom-subs-9335.json']) { try { subs = subs.concat(JSON.parse(fs.readFileSync(path.join(DIR, f), 'utf8'))); } catch {} }
  const h = subs.find(x => followers[x] == null && !(Date.now() - (noProfile[x] || 0) < 7 * 86400e3));
  if (!h) return;
  const u = await xProfile(h, true);
  if (u && u.followers != null) { followers[h] = u.followers; fs.writeFileSync(FOL_F, JSON.stringify(followers)); }
  else { noProfile[h] = Date.now(); fs.writeFileSync(NOPROF_F, JSON.stringify(noProfile)); }
}, 3000);
// accounts Axiom cannot read (suspended / renamed: it answers 500): retried weekly, not after every restart, and kept
// out of the health count, so they do not look like a lookup outage
const NOPROF_F = path.join(DIR, 'no-profile.json');
const noProfile = (() => { try { return JSON.parse(fs.readFileSync(NOPROF_F, 'utf8')); } catch { return {}; } })();
async function followersOf(h) {
  if (followers[h] != null) return followers[h];
  const u = await xProfile(h); if (u && u.followers != null) { followers[h] = u.followers; fs.writeFileSync(FOL_F, JSON.stringify(followers)); }
  return followers[h] ?? 0;
}
const lastAlert = {};
// a dev / team / shiller talking about their own project is not a VIP interaction:
// devs.json (owner-fed: {handle: [token addresses] or ["*"]}) and, automatically, an account that already
// referenced the same project ($SYMBOL, its @, its site or CA) in 2+ earlier posts of the last 14 days
const recent = new Map(); // handle -> [{id, ms, blob}]
function remember(t) {
  const blob = [t.text, ...(t.urls || []), t.subText, ...(t.subUrls || []), ...(t.mentions || []).map(m => '@' + m)].join(' ').toLowerCase();
  const l = recent.get(t.handle) || []; l.push({ id: t.id, ms: t.arrivedMs || t.ms, blob }); recent.set(t.handle, l.filter(x => Date.now() - x.ms < 14 * 86400e3).slice(-400));
}
try { for (const line of fs.readFileSync(path.join(DIR, 'tweets.jsonl'), 'utf8').split(/\r?\n/)) if (line) { try { remember(JSON.parse(line)); } catch {} } } catch {}
function affiliated(s) {
  let devs = {}; try { devs = JSON.parse(fs.readFileSync(path.join(DIR, 'devs.json'), 'utf8')); } catch {}
  const d = devs[s.who]; if (d && (d.includes('*') || d.map(R.norm).includes(s.address))) return 'dev list';
  const keys = [s.address.toLowerCase(), '$' + String(s.symbol).toLowerCase(), s.target && String(s.target).toLowerCase()].filter(k => k && k.length > 3);
  const n = (recent.get(s.who) || []).filter(x => x.id !== s.tweetId && keys.some(k => x.blob.includes(k))).length;
  return n >= 2 ? n + ' earlier posts on it' : null;
}
async function alertWorthy(s) {
  if (untracked().includes(s.who)) return false;
  // per-account rules (vip-rules.json): coins an account pushes all day are its noise (its own daily coin
  // and its clones, matched by symbol); everything else from that account still alerts
  let rules = {}; try { rules = JSON.parse(fs.readFileSync(path.join(DIR, 'vip-rules.json'), 'utf8')); } catch {}
  const rule = rules[s.who];
  if (rule && (rule.ignoreSymbols || []).some(x => String(s.symbol || '').toLowerCase().includes(x.toLowerCase()))) { s.affiliated = 'its daily coin (' + s.symbol + ')'; return false; }
  // reposts count too (owner 2026-12-15): a VIP reposting a project post is an interaction
  const aff = affiliated(s); if (aff) { s.affiliated = aff; return false; }
  if (!(s.start.mc > 0) || s.start.mc > 20e6) return false;
  // a follow / reply / mention / repost of an old, established project's account is not trench news ($BMT followed, then replied to, 2026-12-15)
  // a young coin is held back only for the accounts with a minAgeMin in vip-rules.json: the ones that post new launches all day
  // (owner 2026-12-30; from 2026-12-15 it was every account, under 3 h)
  if (rule?.minAgeMin && s.start.ageMin != null && s.start.ageMin < rule.minAgeMin) { s.affiliated = 'launched ' + (s.start.ageMin < 60 ? Math.round(s.start.ageMin) + ' min' : Math.round(s.start.ageMin / 60) + ' h') + ' before (under ' + rule.minAgeMin / 60 + ' h old)'; return false; }
  if (['follow', 'reply', 'mention', 'quote', 'retweet'].includes(s.how) && s.start.ageMin > 180 * 1440 && s.start.mc > 3e6) { s.affiliated = 'established project (' + Math.round(s.start.ageMin / 1440) + ' days old)'; return false; }
  const f = await followersOf(s.who);
  s.followers = f;
  // trench relevance = how many Axiom traders track the account; followers alone only count for mega accounts
  let sup = {}; try { sup = JSON.parse(fs.readFileSync(path.join(DIR, 'axiom-support.json'), 'utf8')); } catch {}
  s.axiomTrackers = sup[s.who] ?? null;
  // VIP bar: see vipWhy
  let movers = {};
  try { movers = JSON.parse(fs.readFileSync(path.join(DIR, 'movers.json'), 'utf8')); } catch {}
  try { movers = { ...JSON.parse(fs.readFileSync(path.join(DIR, 'movers-live.json'), 'utf8')), ...movers }; } catch {}
  s.mover = movers[s.who] || null;
  s.vip = vipWhy(s.who, f);
  if (!s.vip) return false;
  // after the bar, so only VIPs cost a profile lookup
  const self = await selfLinked(s).catch(() => null); if (self) { s.affiliated = self; return false; }
  // one alert per VIP + target: the same project on two chains (bubblemaps $BMT bsc + solana, 2026-12-15) is one event
  const tk = s.target ? s.who + '|' + String(s.target).toLowerCase() : null;
  if (tk && lastAlert[tk] && s.at - lastAlert[tk] < 6 * 3600e3) return false;
  if (tk) lastAlert[tk] = s.at;
  // a SECOND distinct VIP on the same project within 48 h is the strongest signal there is (owner 2026-12-15): it
  // alerts even inside the 6 h cooldown, marked as such; the same VIP again stays quiet
  const hits = (vipHits[s.address] ||= []).filter(x => s.at - x.at < 48 * 3600e3);
  const others = [...new Set(hits.filter(x => x.who !== s.who).map(x => x.who))];
  const repeat = hits.some(x => x.who === s.who);
  hits.push({ who: s.who, at: s.at }); vipHits[s.address] = hits; saveVipHits();
  if (others.length && !repeat) { s.confluence = others; lastAlert[s.address] = s.at; return true; }
  if (lastAlert[s.address] && s.at - lastAlert[s.address] < 6 * 3600e3) return false;
  lastAlert[s.address] = s.at;
  return true;
}
// every VIP (past the bar and the self filter) that touched a project, kept across restarts for the confluence check
const VIPHITS_F = path.join(DIR, 'vip-hits.json');
const vipHits = (() => { try { return JSON.parse(fs.readFileSync(VIPHITS_F, 'utf8')); } catch { return {}; } })();
function saveVipHits() {
  for (const [a, l] of Object.entries(vipHits)) if (!l.length || Date.now() - l[l.length - 1].at > 7 * 86400e3) delete vipHits[a];
  fs.writeFileSync(VIPHITS_F, JSON.stringify(vipHits));
}
// every alert sent, for the review
const SENT_F = path.join(DIR, 'alerts-sent.jsonl');
const fmtK = (n) => n >= 1e6 ? '$' + (n / 1e6).toFixed(2) + 'M' : '$' + Math.round(n / 1e3) + 'k';
const esc = (s) => String(s).replace(/[&<>]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;' }[c]));
const VERB = { follow: 'followed', reply: 'replied to', quote: 'quoted', mention: 'mentioned', link: 'linked', website: 'linked the site of', 'ca-in-post': 'posted the CA of', 'reply-ca': 'replied with the CA of', 'quote-ca': 'quoted a post with the CA of', retweet: 'reposted', 'retweet-ca': 'reposted a post with the CA of' };
// explicit links: the VIP's own post (reply / quote / repost), the post it answers or quotes, the followed or tagged account, the site
const KIND = { REPLY: 'reply', QUOTE: 'quote', RETWEET: 'repost' };
// what kind of interaction, as an icon + word at the top of the alert (owner 2026-12-15): the post type wins over how it links
// a repost, quote or reply only passes on someone else's words: weaker than linking it yourself, so it is worded that way
const PASS = { RETWEET: 'reposted a post mentioning', QUOTE: 'quoted a post mentioning', REPLY: 'replied mentioning' };
const verbOf = (s) => (['website', 'link', 'mention'].includes(s.how) && PASS[s.type]) || VERB[s.how] || s.how;
const ACT = (s) => s.how === 'follow' ? '➕ follow' : ({ RETWEET: '🔁 repost', REPLY: '💬 reply', QUOTE: '🗨️ quote' })[s.type] || '📝 post';
function links(s) {
  const L = [];
  if (s.tweetId) L.push(`<a href="https://x.com/${s.who}/status/${s.tweetId}">${KIND[s.type] || 'post'}</a>`);
  if (s.subId && s.subHandle) L.push(`<a href="https://x.com/${s.subHandle}/status/${s.subId}">original</a>`);
  if (s.target && String(s.target).startsWith('@')) L.push(`<a href="https://x.com/${String(s.target).slice(1)}">${esc(s.target)}</a>`);
  else if (s.target && s.how === 'website') L.push(`<a href="https://${esc(String(s.target).replace(/^https?:\/\//, ''))}">site</a>`);
  L.push(`<a href="https://dexscreener.com/${s.chain}/${s.address}">chart</a>`);
  return L;
}
// ---------- the admin removes an account from Telegram ----------
// The admin bot only sends (nothing else polls it), so this long-polls its updates: the "🗑 Untrack" button under an
// alert, or a reply "untrack" / "tira" / "remove" to an alert, takes that account off both Axiom lists for good.
const UNTRACKED = path.join(DIR, 'untracked.json');
const untracked = () => { try { return JSON.parse(fs.readFileSync(UNTRACKED, 'utf8')); } catch { return []; } };
async function untrack(h, by = 'owner (telegram)') {
  h = h.toLowerCase().replace(/^@/, '');
  const done = []; let failed = false;
  for (const [port, pg] of Object.entries(pages)) {
    try {
      const r = await Promise.race([new Promise((_, no) => setTimeout(() => no(new Error('axiom timeout')), 15000)), pg.evaluate(async (h) => { const r = await fetch('https://api.axiom.trade/social-tracker/remove', { method: 'POST', credentials: 'include', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ platform: 'twitter', handle: h }) }); return r.status; }, h)]);
      if (r === 200) done.push(port); else log('untrack', h, port, 'status ' + r);
    } catch (e) { failed = true; log('untrack', h, port, e.message); }
  }
  // Axiom unreachable (network / DNS down): retry from the queue on a later loop; the alerts stop now anyway (untracked.json)
  if (failed) { const Q = path.join(DIR, 'untrack-queue.json'); let q = []; try { q = JSON.parse(fs.readFileSync(Q, 'utf8')); } catch {} if (!q.includes(h)) fs.writeFileSync(Q, JSON.stringify([...q, h])); }
  for (const fn of fs.readdirSync(DIR).filter(x => /^axiom-subs(-\d+)?\.json$/.test(x))) {
    try { const l = JSON.parse(fs.readFileSync(path.join(DIR, fn), 'utf8')); if (l.includes(h)) fs.writeFileSync(path.join(DIR, fn), JSON.stringify(l.filter(x => x !== h))); } catch {}
  }
  const u = untracked(); if (!u.includes(h)) { u.push(h); fs.writeFileSync(UNTRACKED, JSON.stringify(u)); }
  // the second feed too; when it does not answer, j7.cjs tries again from untracked.json
  if (await J7.remove(h).catch(e => { log('untrack', h, 'j7', e.message); return false; })) done.push('j7');
  // rotate.cjs never adds anything in rotation-skip.json back
  const sk = path.join(DIR, 'rotation-skip.json'); try { const l = JSON.parse(fs.readFileSync(sk, 'utf8')); if (!l.includes(h)) { l.push(h); fs.writeFileSync(sk, JSON.stringify(l)); } } catch {}
  log('UNTRACK @' + h, 'removed on', done.join(',') || 'no account (already gone?)');
  fs.appendFileSync(path.join(DIR, 'untracked.jsonl'), JSON.stringify({ at: new Date().toISOString(), handle: h, by, removedOn: done }) + '\n');
  return done;
}
async function tgCommands() {
  const T = process.env.ADMIN_BOT_TOKEN, CHAT = String(process.env.ALERT_CHAT_ID || '');
  if (!T || !CHAT) return;
  const call = (m, b) => fetch(`https://api.telegram.org/bot${T}/${m}`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(b), signal: AbortSignal.timeout(40000) }).then(r => r.json());
  let off = 0;
  for (;;) {
    // untracks queued from outside (a button click lost while the network was down): data/untrack-queue.json = ["handle", ...]
    const Q = path.join(DIR, 'untrack-queue.json');
    if (fs.existsSync(Q) && Object.keys(pages).length) { try { const q = JSON.parse(fs.readFileSync(Q, 'utf8')); fs.unlinkSync(Q); for (const h of q) await untrack(String(h)); } catch (e) { log('untrack queue', e.message); } }
    try {
      const r = await call('getUpdates', { offset: off, timeout: 30, allowed_updates: ['callback_query', 'message'] });
      for (const u of r.result || []) {
        off = u.update_id + 1;
        const cq = u.callback_query, m = u.message;
        if (cq && String(cq.message?.chat?.id) === CHAT && /^untrack:\w{1,15}$/.test(cq.data || '')) {
          const h = cq.data.slice(8);
          log('tg button untrack @' + h);
          await call('answerCallbackQuery', { callback_query_id: cq.id, text: 'untracking @' + h + '…' }).catch(() => {});
          const done = await untrack(h);
          await call('editMessageReplyMarkup', { chat_id: cq.message.chat.id, message_id: cq.message.message_id, reply_markup: { inline_keyboard: [[{ text: '✅ @' + h + ' untracked' + (done.length ? '' : ' (was not on the list)'), callback_data: 'noop' }]] } });
        } else if (cq) await call('answerCallbackQuery', { callback_query_id: cq.id });
        else if (m && String(m.chat?.id) === CHAT && /^(untrack|tira|remove|apaga)\b/i.test(m.text || '')) {
          const h = (m.text.match(/@(\w{1,15})/) || (m.reply_to_message?.text || '').match(/(?:VIP test|X Major Interaction)[^@]*@(\w{1,15})/) || [])[1];
          if (!h) continue;
          const done = await untrack(h);
          await call('sendMessage', { chat_id: m.chat.id, reply_to_message_id: m.message_id, text: '✅ @' + h + ' untracked' + (done.length ? '' : ' (was not on the list)') });
        }
      }
    } catch (e) { log('tg poll', e.message, e.cause?.code || e.cause?.message || ''); await new Promise(z => setTimeout(z, 5000)); }
  }
}

// ---------- the FomoFaster backend: every alert (with a copy of its post) and how high the coin went, for the feed and the win posts ----------
const X = require('./xcard.cjs');
const BACKEND = process.env.BACKEND_URL || 'http://127.0.0.1:8000';
async function toBackend(route, body) {
  try {
    const r = await fetch(BACKEND + '/api/internal/xmajor/' + route, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body), signal: AbortSignal.timeout(10000) });
    if (!r.ok) log('backend', route, r.status);
  } catch (e) { log('backend', route, e.message); }
}
// a coin the admin removed for everyone (feed's "Remove for everyone") is dropped whole: no admin copy, no users' send, not stored.
// If the backend can't answer, the alert goes ahead (the backend still keeps it from the users).
async function removedForEveryone(address) {
  try {
    const r = await fetch(BACKEND + '/api/internal/xmajor/removed?address=' + encodeURIComponent(address), { signal: AbortSignal.timeout(3000) });
    return r.ok && (await r.json()).removed === true;
  } catch { return false; }
}
// the post; a repost's own id is often not served to a guest, so then the original (subId), then the account it touched
const cards = new Map();
function cardFor(tweetId, subId, target) {
  const k = [tweetId, subId, target].join('|');
  const hit = cards.get(k); if (hit) return hit.p;
  const p = (async () => {
    let card = tweetId ? await X.tweetCard(tweetId) : null;
    if (!card && subId) card = await X.tweetCard(subId);
    if (!card && target && String(target).startsWith('@')) card = await X.profileCard(target);
    return card;
  })().catch(() => null);
  cards.set(k, { at: Date.now(), p });
  for (const [kk, v] of cards) if (Date.now() - v.at > 10 * 60e3) cards.delete(kk);
  return p;
}
// what the checks after the token lookup will ask, asked right away and side by side: the VIP's profile, the touched
// account's profile and the post card (each lookup is shared with the check that needs it, so nothing runs twice)
function warmUp(src, cands) {
  xProfile(src.handle).catch(() => {});
  for (const t of new Set(cands.map(c => c.target).filter(t => t && String(t).startsWith('@')))) xProfile(t).catch(() => {});
  const t0 = cands.find(c => c.target && String(c.target).startsWith('@'))?.target || null;
  cardFor(src.tweetId || null, src.subId || null, t0);
}
async function publishAlert(s) {
  s.id = s.id || Date.now().toString(36);
  const tc0 = Date.now();
  const cardP = cardFor(s.tweetId || null, s.subId || null, s.target && String(s.target).startsWith('@') ? s.target : null);
  const NONE = Symbol('none');
  let card = await Promise.race([cardP, Promise.resolve(NONE)]);
  const late = card === NONE; if (late) card = null;
  if (s.timing) s.timing.card = late ? 'later' : Date.now() - tc0;
  const tb0 = Date.now();
  await toBackend('alert', {
    key: s.id, at: new Date(s.at).toISOString(), who: s.who, whoFollowers: s.followers ?? null, why: s.vip ? String(s.vip).replace(/\s*Axiom\b/g, '') : null, how: s.how, type: s.type || null, act: ACT(s),
    verb: verbOf(s), target: s.target || null, chain: s.chain, address: s.address, symbol: s.symbol, name: s.name || null, mc: s.start.mc, liq: s.start.liq,
    link: s.evidence?.length ? String(s.evidence[0]).replace(/^🔎 LINK: /, '') : (s.why || null), text: s.text || null,
    checks: (s.evidence || []).slice(1),
    tweetId: s.tweetId || null, subHandle: s.subHandle || null, subId: s.subId || null, confluence: s.confluence || null, card,
  });
  if (s.timing) s.timing.backend = Date.now() - tb0;
  // the card when it is there: the feed shows a default card from the alert until then
  if (late) cardP.then(c => { if (c) toBackend('card', { key: s.id, card: c }); });
}

// one TIMING line + one data/timings.jsonl line per alert, after publishAlert has finished
function logTiming(s, arrivedMs) {
  try {
    const t = s.timing || {}; t.total = Date.now() - (arrivedMs || s.at);
    const f = (v) => (v == null ? '-' : typeof v === 'number' ? v + 'ms' : v);
    log('TIMING', '@' + s.who, '$' + s.symbol, 'x=' + f(t.x), 'resolve=' + f(t.resolve), 'dex=' + f(t.dex), 'owns=' + f(t.owns), 'evidence=' + f(t.evidence), 'worthy=' + f(t.worthy), 'tg=' + f(t.tg), 'card=' + f(t.card), 'backend=' + f(t.backend), 'total=' + f(t.total));
    append('timings.jsonl', { at: new Date().toISOString(), who: s.who, symbol: s.symbol, how: s.how, via: s.via || null, timing: t });
  } catch {}
}

async function notifyOwner(s) {
  if (!process.env.ADMIN_BOT_TOKEN || !process.env.ALERT_CHAT_ID) return;
  // Telegram turns bare @name into a TELEGRAM user link and $SYM into its own search: wrap every one in an explicit link
  const chart = `https://dexscreener.com/${s.chain}/${s.address}`;
  const xl = (t) => esc(t).replace(/(^|[^\w/])@(\w{1,15})/g, (m, pre, h) => `${pre}<a href="https://x.com/${h}">@${h}</a>`)
    .replace(/(^|[^\w])\$([A-Za-z][\w]{0,14})/g, (m, pre, sym) => sym.toLowerCase() === String(s.symbol).toLowerCase() ? `${pre}<a href="${chart}">$${sym}</a>` : `${pre}${sym.toUpperCase()}`);
  const fol = (n) => n >= 1e6 ? (n / 1e6).toFixed(1) + 'M' : n >= 1e3 ? Math.round(n / 1e3) + 'k' : String(n || 0);
  s.id = s.id || Date.now().toString(36);
  // decluttered 2026-12-15 (owner): header, market, CA, the one line saying how the post points at the coin, the post, one line of links
  const why = s.vip && s.vip !== 'mega account' ? ' · ' + esc(s.vip) : '';
  const html = (s.confluence ? `🔥 <b>2nd major account on this project</b> (after ${s.confluence.map(h => xl('@' + h)).join(', ')})\n` : '') + `𝕏 <b>X Major Interaction</b> · ${ACT(s)}\n${xl('@' + s.who)} (${fol(s.followers)}${why}) ${verbOf(s)} ${s.target ? xl(s.target) + ' → ' : ''}<b><a href="${chart}">$${esc(s.symbol)}</a></b> (${s.chain})\n` +
    `mc ${fmtK(s.start.mc)} · liq ${fmtK(s.start.liq)}\n<code>${s.address}</code>\n\n` + (s.evidence?.length ? xl(String(s.evidence[0]).replace(/^🔎\s*(LINK:\s*)?/u, '')) : xl(s.why || '')) + (s.text ? `\n<i>“${xl(s.text.slice(0, 160))}”</i>` : '') + '\n\n' + links(s).join(' · ') + (s.via ? ' · via ' + (s.via === 'j7' ? 'J7' : 'Axiom') : '');
  const sent = () => fs.appendFileSync(SENT_F, JSON.stringify({ id: s.id, tgMsgId: s.tgMsgId ?? null, at: new Date().toISOString(), who: s.who, how: s.how, target: s.target || null, symbol: s.symbol, address: s.address, chain: s.chain, vip: s.vip || null, confluence: s.confluence || null, trackers: s.axiomTrackers ?? null, via: s.via || null }) + '\n');
  // ADMIN_ALERTS=off in .env: the alert still goes to the users, the feed and the review file, only the admin's own copy stops
  if (process.env.ADMIN_ALERTS === 'off') return sent();
  for (let i = 0; i < 3; i++) {
    try {
      const r = await fetch(`https://api.telegram.org/bot${process.env.ADMIN_BOT_TOKEN}/sendMessage`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ chat_id: process.env.ALERT_CHAT_ID, text: html, parse_mode: 'HTML', disable_web_page_preview: true, reply_markup: { inline_keyboard: [[{ text: '🗑 Untrack @' + s.who, callback_data: 'untrack:' + s.who }]] } }), signal: AbortSignal.timeout(10000) });
      if (r.ok) { try { s.tgMsgId = (await r.json()).result?.message_id ?? null; } catch {} sent(); return; }
    } catch {}
    await new Promise(r => setTimeout(r, 2000));
  }
}

// Is this @ / site really the project's? Any coin can put x.com/claudeai or cointelegraph.com in its metadata.
// Accept when the name matches (moltbunker.com <-> MOLT BUNKER, @skynetonsol <-> $SKYNET), or when the X profile
// points back at the token (its CA or the token's own site in the bio / link). Returns the reason or null.
const alnum = (x) => String(x || '').toLowerCase().replace(/[^a-z0-9]/g, '');
const ownCache = new Map();
const STOP = new Set(['coin', 'token', 'labs', 'finance', 'protocol', 'network', 'official', 'wrapped', 'corporation', 'company', 'meme', 'solana', 'inu']);
function nameMatches(label, p) {
  const sym = alnum(p.baseToken.symbol), name = alnum(p.baseToken.name), lab = alnum(label);
  const words = String(p.baseToken.name || '').toLowerCase().split(/[^a-z0-9]+/).filter(w => w.length >= 4 && !STOP.has(w));
  return lab.length >= 4 && ((sym.length >= 3 && lab.includes(sym) && lab !== sym) || (name.length >= 4 && (lab.includes(name) || name.includes(lab))) || words.some(w => lab.includes(w)));
}
// The coins an account names in its own bio. A bio that holds a contract no market knows yet (a launchpad or 0x address) still names
// another coin: `unknown`. Any other unknown address may be a wallet and says nothing.
async function bioCoins(text) {
  const coins = await R.casInBio(text).catch(() => []);
  return { coins: coins.slice(0, 2), unknown: !coins.length && /\b(0x[a-fA-F0-9]{40}|[1-9A-HJ-NP-Za-km-z]{28,40}(pump|bonk))\b/.test(text) };
}
async function owns(c, p) {
  const t = String(c.target || '').replace(/^@/, '').toLowerCase();
  if (!t) return null;
  const key = t + '|' + c.address;
  if (ownCache.has(key)) return ownCache.get(key);
  const label = c.how === 'website' ? t.split('.').slice(0, -1).join('') : t;
  const nameMatch = nameMatches(label, p);
  let res = null;
  if (c.how === 'website') {
    res = nameMatch ? `$${p.baseToken.symbol}'s site is ${c.target} (name match)` : null;
  } else {
    // read the X profile: a CA in the bio settles it; a big account (celebrity, brand) needs exactly that,
    // since coins copy famous names (Lil Pump, Tesla, Claude)
    const u = await xProfile(t);
    if (!u) return null; // profile unknown: fail closed, retry next time
    // the answer is not kept: the bio may name its coin tomorrow, and the profile itself is
    const text = [u.description, u.bioDescription].join(' '), bio = text.toLowerCase();
    if (bio.includes(c.address.toLowerCase())) return `${c.target}'s bio has the CA`;
    // the account says which coin is its own: no other coin can be, whatever that coin's metadata says
    const own = await bioCoins(text);
    if (own.coins.length || own.unknown) { c.bioCoins = own.coins; return null; }
    return !nameMatch || (u.followers ?? 0) >= 300000 ? null : `$${p.baseToken.symbol}'s X account is ${c.target} (name match, ${(u.followers || 0) >= 1000 ? Math.round(u.followers / 1e3) + 'k' : (u.followers || 0)} followers)`;
  }
  ownCache.set(key, res);
  return res;
}

// Binary evidence for the alert: WHERE the link came from (one line), then each check with ✅ / ❌.
// Token facts come from its pump.fun / DexScreener metadata (p.info), account facts from the X profile.
const hostIs = (a, b) => { const h = (u) => { try { return new URL(/^https?:/i.test(u) ? u : 'https://' + u).hostname.toLowerCase().replace(/^www\./, ''); } catch { return ''; } }; return !!a && !!b && h(a) === h(b); };
async function evidence(c, p, src) {
  const S = '$' + p.baseToken.symbol;
  const acct = c.target && String(c.target).startsWith('@') ? String(c.target).slice(1).toLowerCase() : null;
  const tokX = (p.info?.socials || []).filter(x => /twitter|x/.test(x.type || '') || /(x|twitter)\.com\//i.test(x.url || '')).map(x => String(x.url || '').replace(/^https?:\/\/(www\.)?(x|twitter)\.com\//i, '').split(/[/?]/)[0].toLowerCase()).filter(Boolean);
  const tokSites = (p.info?.websites || []).map(w => w.url).filter(Boolean);
  const kind = ({ RETWEET: 'repost', REPLY: 'reply', QUOTE: 'quote' })[src.type] || 'post';   // say what it was: "@x's repost links ..."
  const via = {
    'token-x': `${S} lists @${acct} as its X (pump.fun / DexScreener metadata)`,
    'bio-ca': `@${acct}'s bio has ${S}'s CA`,
    'profile-link-ca': `@${acct}'s profile link has ${S}'s CA`,
    'pinned-ca': `@${acct}'s pinned post has ${S}'s CA`,
    'timeline-ca': `@${acct}'s recent posts share ${S}'s CA`,
    'profile-site': `@${acct}'s profile link (${c.site || ''}) is ${S}'s website`,
    'post-ca': `@${src.handle}'s ${kind} contains the CA`,
    'sub-ca': `the post by ${c.target || '?'} that @${src.handle} replied to / quoted contains the CA`,
    'post-site': `@${src.handle}'s ${kind} ${kind === 'post' ? 'links' : 'mentions'} ${c.site || c.target}, which is ${S}'s website`,
    'search-x': `found live: ${S} lists @${acct} as its X (DexScreener search)`,
    'search-site': `found live: ${S}'s website is ${c.site || c.target} (DexScreener search)`,
  }[c.src] || c.src || c.how;
  const L = [`🔎 LINK: ${via}`];
  const yn = (ok, t) => L.push(`${ok ? '✅' : '❌'} ${t}`);
  const bare = (w) => w.replace(/^https?:\/\/(www\.)?/, '').replace(/\/$/, '');
  if (acct) {
    const u = await xProfile(acct) || {};
    const bio = [u.description, u.bioDescription, c.profileBio, c.profileUrl].join(' ').toLowerCase();
    const fol = u.followers ?? c.profileFollowers;
    yn(tokX.includes(acct), `X in ${S}'s metadata: ${tokX.length ? tokX.map(h => '@' + h).join(', ') : 'none'}`);
    yn(bio.includes(c.address.toLowerCase()), `CA in @${acct}'s bio / profile link`);
    if (tokSites.length) yn(!!c.profileUrl && tokSites.some(w => hostIs(w, c.profileUrl)), `${S}'s website (${tokSites.map(bare).join(', ')}) = @${acct}'s profile link${c.profileUrl ? ' (' + bare(c.profileUrl) + ')' : ''}`);
    yn(nameMatches(acct, p), `@${acct} name matches ${S} / "${p.baseToken.name}"`);
    L.push(`👥 @${acct} has ${fol == null ? '?' : Number(fol).toLocaleString('en-US')} followers`);
  } else if (c.how === 'website') {
    yn(tokSites.some(w => hostIs(w, 'https://' + c.target)), `website in ${S}'s metadata: ${tokSites.map(bare).join(', ') || 'none'}`);
    yn(nameMatches(String(c.target).split('.').slice(0, -1).join(''), p), `site name matches ${S} / "${p.baseToken.name}"`);
  }
  return L;
}

const signals = new Map();
// the sources of one post answer one by one, so emit runs several times at once: the same coin found twice waits for the first to end
const emitting = new Map();
// A coin that only CLAIMS a project (its own metadata lists the project's X or site; nothing of the project names the coin back) must be
// older than the touch by this much. When a big account touches a project, bots launch a coin with its name, X and site within
// seconds, also for projects that have no coin at all, and the next big account to touch it would make us alert the bot's coin.
// A contract in the post, the bio or the project's own posts is no claim: that coin may be seconds old (owner 2026-12-30).
const CLAIM_MIN_AGE = 2 * 60e3;
async function tooNewToClaim(c, p, why, at) {
  if (/ca/.test(c.how) || /-ca$/.test(c.src || '') || /bio has the CA/.test(why)) return false;
  let born = Math.min(p.pairCreatedAt || Infinity, c.created || Infinity);
  if (born === Infinity || at - born >= CLAIM_MIN_AGE) return false;
  // a coin that just left the curve has a new pool but is not new
  if (p.via !== 'pump.fun' && /pump$/.test(c.address)) born = Math.min(born, (await R.pumpCoin(c.address).catch(() => null))?.pairCreatedAt || Infinity);
  return at - born < CLAIM_MIN_AGE;
}
async function emit(src, cands) {
  if (cands.length && relevant(src.handle)) warmUp(src, cands);   // only accounts past the VIP bar can alert
  const alerted = src.alerted || new Set(); // one alert per project: the same coin on two chains (BMT on solana + bsc) was two alerts
  for (const c of cands) {
    const key = src.handle + '|' + R.norm(c.address);
    while (emitting.has(key)) await emitting.get(key);
    if (signals.has(key)) continue;
    if (c.how === 'website' && alerted.has('refused ' + key)) continue;   // the account this post names is not the coin's
    let free; emitting.set(key, new Promise(r => { free = r; }));
    try {
    let p = null;
    const td0 = Date.now(), removedP = removedForEveryone(c.address);
    try { p = (await R.dexTokens(c.chain, [c.address]))[R.norm(c.address)]; health.dexOk++; } catch { health.dexFail++; }
    const dexMs = Date.now() - td0;
    if (!p) { log('no market data', c.how, '@' + src.handle, c.target || '', '$' + (c.symbol || c.address), dexMs + 'ms'); continue; }
    if (await removedP) { log('skip removed-for-everyone', c.how, '@' + src.handle, '$' + p.baseToken.symbol); continue; }
    const s = snap(p);
    const to0 = Date.now();
    const why = /ca/.test(c.how) ? 'CA written in the post' : await owns(c, p);
    const ownsMs = Date.now() - to0;
    if (!why) {
      alerted.add('refused ' + key); log(c.bioCoins ? 'skip, the bio names another coin' : 'skip not-owned', c.how, '@' + src.handle, c.target, '$' + p.baseToken.symbol);
      if (c.bioCoins?.length) await emit(src, c.bioCoins.map(x => ({ ...x, how: c.how, target: c.target, src: 'bio-ca', profileUrl: c.profileUrl, profileBio: c.profileBio, profileFollowers: c.profileFollowers })));
      continue;
    }
    if (await tooNewToClaim(c, p, why, src.arrivedMs || Date.now())) { log('skip, claims the project but is under 2 min old', c.how, '@' + src.handle, c.target, '$' + p.baseToken.symbol, c.address); continue; }
    const te0 = Date.now();
    const sig = { at: Date.now(), who: src.handle, how: c.how, target: c.target, tweetId: src.tweetId || null, type: src.type || null, subId: src.subId || null, subHandle: src.subHandle || null, text: (src.text || '').slice(0, 280), latMs: src.latMs ?? null,
      chain: c.chain, address: R.norm(c.address), symbol: p.baseToken.symbol, name: p.baseToken.name, why, among: c.among || null, evidence: await evidence(c, p, src).catch(() => []), start: s, checks: [], via: src.via || null, k: src.k || null };
    const evidenceMs = Date.now() - te0;
    if (src.suggest) { append('j7-suggest.jsonl', { at: sig.at, who: sig.who, followers: followers[sig.who] ?? null, how: sig.how, target: sig.target, tweetId: sig.tweetId, chain: sig.chain, address: sig.address, symbol: sig.symbol, mc: s.mc, liq: s.liq, ageMin: s.ageMin }); continue; }
    signals.set(key, sig);
    const tw0 = Date.now();
    sig.alert = await alertWorthy(sig);
    const worthyMs = Date.now() - tw0;
    if (sig.alert && alerted.has(String(sig.symbol).toLowerCase())) { sig.alert = false; sig.affiliated = 'same project on another chain, already alerted'; }
    if (sig.alert) alerted.add(String(sig.symbol).toLowerCase());
    append('signals.jsonl', sig);
    if (sig.alert) { sig.timing = { x: src.latMs ?? null, resolve: src.resolveMs ?? null, resolveParts: src.resolveParts || null, dex: dexMs, owns: ownsMs, evidence: evidenceMs, worthy: worthyMs }; sig.pipeMs = Date.now() - (src.arrivedMs || sig.at); log('ALERT', sig.how, '@' + sig.who, sig.target || '', '$' + sig.symbol, 'pipeline', sig.pipeMs + 'ms'); const tg0 = Date.now(); /* admin copy and the users' send run side by side: the admin message never holds the users up */ Promise.all([notifyOwner(sig).catch(e => log('tg err', e.message)).then(() => { sig.timing.tg = Date.now() - tg0; }), publishAlert(sig).catch(e => log('backend err', e.message))]).then(() => logTiming(sig, src.arrivedMs)); }
    log('SIGNAL', c.how, '@' + src.handle, '->', c.target || '', '$' + sig.symbol, c.chain, 'mc', s.mc, 'liq', s.liq, 'age', s.ageMin + 'm', (src.latMs ?? '') + 'ms');
    } finally { emitting.delete(key); free(); }
  }
}

// ---------- Axiom ----------
// One interaction = one post (its X number, the same in every feed) or one follow (who > whom). The first feed to bring it is used;
// a repeat only adds what the first copy lacked (a name, a link, the quoted post), and emit() keeps one alert per account and coin.
const seen = new Map();
const DAY = 86400e3;
setInterval(() => { for (const [k, v] of seen) if (Date.now() - v.at > DAY) seen.delete(k); }, 3600e3);
const postKey = (id) => 't:' + id, followKey = (who, target) => 'f:' + who + '>' + String(target).toLowerCase();
// after a restart: what the last day already brought is not new
function loadSeen() {
  const lines = (f) => { try { return fs.readFileSync(path.join(DIR, f), 'utf8').split(/\r?\n/); } catch { return []; } };
  for (const l of lines('tweets.jsonl').slice(-60000)) { try { const t = JSON.parse(l); if (Date.now() - t.arrivedMs < DAY) seen.set(postKey(t.id), { at: t.arrivedMs, via: t.via || 'axiom', other: 'restart' }); } catch {} }
  for (const l of lines('events.jsonl').slice(-20000)) { try { const o = JSON.parse(l); if (o.kind === 'following_update' && o.target && Date.now() - o.arrivedMs < DAY) seen.set(followKey(o.handle, o.target), { at: o.arrivedMs, via: o.via || 'axiom', other: 'restart' }); } catch {} }
}
loadSeen();
// data/sources.jsonl, for accounts that can alert: which feed was first and by how much, or that only one brought it (after 10 min)
function noteSource(key, k, who) { if (k.noted || k.other === 'restart') return; k.noted = true; append('sources.jsonl', { k: key, who, at: k.at, first: k.via, lagMs: k.other ? k.lag : null }); }
const waiting = new Map();
setInterval(() => { for (const [key, w] of waiting) if (Date.now() - w.k.at > 600e3) { noteSource(key, w.k, w.who); waiting.delete(key); } }, 60e3);
// true for a new interaction
function firstTime(key, via, arrived, who) {
  const k = seen.get(key);
  if (!k) { const n = { at: arrived, via }; seen.set(key, n); if (key[0] !== 'x' && relevant(who)) waiting.set(key, { k: n, who }); return true; }
  if (k.via !== via && !k.other) { k.other = via; k.lag = arrived - k.at; if (waiting.delete(key)) noteSource(key, k, who); }
  return false;
}
const bareUrl = (x) => String(x).toLowerCase().replace(/^https?:\/\/(www\.)?/, '').replace(/[\/…]+$/, '');
const CA_RE = /\b[1-9A-HJ-NP-Za-km-z]{32,44}\b|\b0x[a-fA-F0-9]{40}\b/g;
function parts(t) {
  return { names: new Set([...t.mentions, t.subHandle].filter(Boolean)), urls: new Set([...t.urls, ...t.subUrls].map(bareUrl)), cas: new Set((t.text + ' ' + t.subText + ' ' + t.urls.concat(t.subUrls).join(' ')).match(CA_RE) || []) };
}
// what a second copy of a post adds to the first, or null
function newIn(t, p) {
  const n = parts(t), names = t.mentions.filter(m => !p.names.has(m)), sub = t.subHandle && !p.names.has(t.subHandle) ? t.subHandle : null;
  const ownUrl = (x) => !p.urls.has(bareUrl(x)) && !/^(t\.co|pic\.twitter\.com|(x|twitter)\.com\/.+\/)/.test(bareUrl(x));
  const urls = t.urls.filter(ownUrl), subUrls = t.subUrls.filter(ownUrl), cas = [...n.cas].filter(c => !p.cas.has(c));
  for (const k of ['names', 'urls', 'cas']) for (const x of n[k]) p[k].add(x);
  if (!names.length && !sub && !urls.length && !subUrls.length && !cas.length) return null;
  const inText = cas.some(c => t.text.includes(c)), inSub = cas.some(c => t.subText.includes(c));
  return { ...t, mentions: names, urls, subUrls, text: inText ? t.text : '', subText: inSub ? t.subText : '', subHandle: sub || (inSub || subUrls.length ? t.subHandle : null) };
}
// a lookup of an account that can alert says how it ended (outage.cjs): fine, an error, or no answer at all
const look = (who, p) => (relevant(who) ? OUT.watch('look', p) : p);
const broke = (what) => (e) => { OUT.fail('look', e); log(what, e.message); };
const urlsOf = (b) => (b?.urls || []).map(u => String(u.url || u.expanded_url || u)).filter(Boolean);
async function onAxiomFrame(raw) {
  if (!raw || raw[0] !== '{' || !raw.includes('"platform"')) return;
  let e; try { e = JSON.parse(raw); } catch { return; }
  return onEvent(e, 'axiom');
}
// known = false: an account only J7 brings, not on our lists
async function onEvent(e, via, known = true) {
  const arrived = e.arrivedMs || Date.now();
  const who = String(e.handle || '').toLowerCase();
  if (via === 'j7') {
    if (untracked().includes(who)) return;
    if (e.followers != null && followers[who] == null) followers[who] = e.followers;
    if (!known && !relevant(who)) return;
  }
  const ftarget = e.kind === 'following_update' ? e.payload?.following?.handle : null;
  const key = e.kind === 'tweet' ? postKey(String(e.payload?.tweet?.id || e.id)) : ftarget ? followKey(who, ftarget) : 'x:' + e.id + ':' + e.kind;
  const fresh = known ? firstTime(key, via, arrived, who) : !seen.has(key) && !!seen.set(key, { at: arrived, via, other: 'suggest' });
  if (!fresh && e.kind !== 'tweet') return;
  if (e.kind === 'tweet') {
    const tw = e.payload?.tweet || {}; const sub = tw.subtweet || {};
    const t = { id: String(tw.id || e.id), handle: who, type: tw.type, ms: idMs(tw.id || e.id), arrivedMs: arrived,
      text: tw.body?.text || '', urls: urlsOf(tw.body), mentions: (tw.body?.mentions || []).map(m => String(m.handle).toLowerCase()),
      subId: sub.id ? String(sub.id) : null, subHandle: sub.author?.handle ? String(sub.author.handle).toLowerCase() : null, subText: sub.body?.text || '', subUrls: urlsOf(sub.body) };
    t.latMs = t.arrivedMs - t.ms; t.via = via;
    const k = seen.get(key);
    if (!fresh) {
      // the same post again, from the other feed or filled in later
      if (!k.parts || !relevant(who) || SCANNERS.has(who)) return;
      const add = newIn(t, k.parts); if (!add) return;
      const ts0 = Date.now(), tm2 = {};
      log('more in the ' + via + ' copy @' + who, t.id, [...add.mentions.map(m => '@' + m), add.subHandle && '@' + add.subHandle, ...add.urls, ...add.subUrls].filter(Boolean).join(' ').slice(0, 160));
      await look(who, R.resolvePost(add, { live: true, tm: tm2, onFound: (cands) => emit({ handle: who, arrivedMs: arrived, tweetId: t.id, type: t.type, subId: t.subId, subHandle: t.subHandle, text: t.text, latMs: t.latMs, resolveMs: Date.now() - ts0, resolveParts: tm2, alerted: k.alerted, via, k: key, suggest: !known }, cands).catch(broke('emit err')) }));
      return;
    }
    k.parts = parts(t); k.alerted = new Set();
    if (known) { append('tweets.jsonl', t); health.tweets++; }
    if (SCANNERS.has(who)) return;
    const tm = {}, tr0 = Date.now();
    // the poster's follower count is read while the coin is looked up, not after (a first-seen poster cost 824 ms after the lookup)
    if (relevant(who) && followers[who] == null) followersOf(who).catch(() => {});
    // the X profiles the checks after the lookup read (the poster's own for the self check, the named accounts' for the owner
    // check) start now, alongside the lookup: read after it, they cost 0.6-1.2 s on 10 of 30 alerts (12-17)
    if (relevant(who)) for (const h of [who, t.subHandle, ...t.mentions].filter((x, i, a) => x && a.indexOf(x) === i).slice(0, 7)) xProfile(h).catch(() => {});
    const alerted = k.alerted;
    const srcOf = () => ({ handle: who, via, k: key, suggest: !known, arrivedMs: arrived, tweetId: t.id, type: t.type, subId: t.subId, subHandle: t.subHandle, text: t.text, latMs: t.latMs, resolveMs: Date.now() - tr0, resolveParts: tm, alerted });
    const onFound = (cands) => emit(srcOf(), cands).catch(broke('emit err'));
    // Axiom cuts long posts ("…") and lists only the mentions it kept: a big account's monthly roundup named a project
    // at character 2200 of 4091 and we never saw it. For an account that can alert, the whole post is read from X while
    // what the cut one names is already looked up; then only what the whole one adds.
    if (/…\s*$/.test(t.text) && relevant(who)) {
      const cutWord = (t.text.match(/\S*…\s*$/) || [''])[0].replace(/…\s*$/, '').toLowerCase();
      const first = { ...t, text: t.text.replace(/\S*…\s*$/, ''), mentions: t.mentions.filter(m => !cutWord.includes('@' + m)), urls: t.urls.filter(x => !/…/.test(x)) };
      const early = look(who, R.resolvePost(first, { tm, onFound })).catch(e => log('resolve err', e.message));
      const tf0 = Date.now();
      const full = await X.tweetCard(t.id).catch(() => null);
      if (full && full.text && full.text.length > t.text.length) {
        t.text = full.text;
        t.mentions = [...new Set([...t.mentions, ...(full.text.match(/@(\w{1,15})/g) || []).map(m => m.slice(1).toLowerCase())])];
        t.urls = [...new Set([...t.urls, ...(full.text.match(/https?:\/\/[^\s)]+/g) || [])])];
        tm.fullText = Date.now() - tf0;
        const p2 = parts(t); for (const x of ['names', 'urls', 'cas']) for (const y of p2[x]) k.parts[x].add(y);
        log('full text @' + who, t.id, full.text.length + ' chars,', t.mentions.length, 'mentions', tm.fullText + 'ms');
      }
      const rest = { ...t, subHandle: null, subText: '', subUrls: [], mentions: t.mentions.filter(m => !first.mentions.includes(m) && m !== t.subHandle), urls: t.urls.filter(x => !first.urls.includes(x)) };
      await Promise.all([early, look(who, R.resolvePost(rest, { tm, onFound }))]);
    } else await look(who, R.resolvePost(t, { live: relevant(who), tm, onFound }));
    if (known) remember(t);
  } else {
    const p = e.payload || {};
    const target = p.following?.handle || null;
    const o = { id: e.id, handle: who, kind: e.kind, arrivedMs: arrived, target, targetFollowers: p.following?.metrics?.followers ?? null,
      targetBio: p.following?.profile?.description?.text?.slice(0, 300) || null, targetUrl: p.following?.profile?.url?.url || null,
      userBio: p.user?.profile?.description?.text?.slice(0, 300) || null };
    o.via = via; if (known) append('events.jsonl', o);
    if (e.kind === 'following_update' && target) {
      const tr0 = Date.now();
      // the event itself carries the followed account's profile
      const fp = p.following.profile || {}, prof = fp.name && fp.description?.text != null && o.targetFollowers != null ? { userName: target, name: fp.name, followers: o.targetFollowers, description: fp.description.text, bioDescription: fp.description.text, site: o.targetUrl } : null;
      if (prof) keepGiven(target.toLowerCase(), prof);
      if (relevant(who)) { xProfile(who).catch(() => {}); xProfile(target).catch(() => {}); }   // read alongside the lookup (see above)
      const alerted = new Set(); let any = false;
      // each source alerts when it answers, without waiting for the slowest one
      const found = (src) => async (l) => {
        if (!l.length) return; any = true;
        await emit({ handle: who, arrivedMs: arrived, resolveMs: Date.now() - tr0, alerted, via, k: key, suggest: !known }, l.map(x => ({ ...x, ...src(x), how: 'follow', target: '@' + target.toLowerCase(), profileUrl: o.targetUrl, profileBio: o.targetBio, profileFollowers: o.targetFollowers })));
      };
      const jobs = [
        R.byHandle(target, relevant(who), prof).then(found(() => ({}))),
        (relevant(who) ? R.casInBio : R.casIn)(o.targetBio || '').then(found(() => ({ src: 'bio-ca' }))),
        R.casIn(o.targetUrl || '').then(found(() => ({ src: 'profile-link-ca' }))),
        o.targetUrl ? R.byDomainLive(o.targetUrl, relevant(who)).then(found(x => ({ src: x.src === 'search-site' ? 'search-site' : 'profile-site', site: o.targetUrl }))) : null,
      ];
      await look(who, Promise.all(jobs.map(j => j && j.catch(broke('follow err')))));
      log('FOLLOW @' + who, '-> @' + target, '(' + o.targetFollowers + ')', any ? 'HAS TOKEN' : '');
    } else if (o.userBio) {
      await emit({ handle: who }, (await R.casIn(o.userBio)).map(x => ({ ...x, how: 'own-bio-ca', target: null })));
    }
  }
}

let lastAxiomFrame = Date.now();
// Two Axiom accounts, two X lists: 9334 = account 1 (500 slots, its Chrome is shared with other local tools), 9335 = account 2
// (1000 slots). Each has a Chrome profile of its own, in AXIOM1_PROFILE and AXIOM2_PROFILE, and its Chrome is started here if missing.
const ACCOUNTS = [9334, 9335];
const lastFrame = {};
async function cdpUp(port) { try { return (await fetch('http://127.0.0.1:' + port + '/json/version', { signal: AbortSignal.timeout(3000) })).ok; } catch { return false; } }
const CHROMES = {
  9334: { profile: process.env.AXIOM1_PROFILE, flags: ['--remote-debugging-address=127.0.0.1', '--start-maximized', '--disable-background-timer-throttling', '--disable-renderer-backgrounding', '--disable-backgrounding-occluded-windows'] },
  9335: { profile: process.env.AXIOM2_PROFILE, flags: ['--start-minimized'] },
};
// false when it is not up and has no profile to start it from; an error when it does not come up (connect() tries again)
async function ensureChrome(port) {
  if (await cdpUp(port)) return true;
  const { profile, flags } = CHROMES[port]; if (!profile) return false;
  log('starting the Chrome of Axiom account ' + (port === 9334 ? 1 : 2));
  require('child_process').spawn('C:/Program Files/Google/Chrome/Application/chrome.exe', ['--user-data-dir=' + profile, '--remote-debugging-port=' + port, '--no-first-run', '--no-default-browser-check', ...flags, 'about:blank'], { detached: true, stdio: 'ignore' }).unref();
  for (let i = 0; i < 20; i++) { await new Promise(r => setTimeout(r, 1500)); if (await cdpUp(port)) return true; }
  throw new Error('its Chrome did not start');
}
async function axiom(port = 9334) {
  if (!(await ensureChrome(port))) { log('axiom ' + port + ' has no Chrome and no profile set, left out'); return; }
  const b = await chromium.connectOverCDP('http://127.0.0.1:' + port);
  lastFrame[port] = Date.now();
  // Axiom Chrome gone: exit, the supervisor starts us again and we start that Chrome
  b.on('disconnected', () => { log('axiom chrome ' + port + ' disconnected, exiting'); process.exit(1); });
  const ctx = b.contexts()[0];
  let page = null, openedAt = Date.now();
  // close tabs left by an earlier run of this script (marked via window.name)
  for (const pg of ctx.pages()) { try { if (await pg.evaluate(() => window.name) === 'vipwatch') { await pg.close(); await new Promise(r => setTimeout(r, 3000)); } } catch {} }
  const open = async () => {
    // the pause lets the old tab's process end: a new tab opened at once moves into it, and the memory is never given back
    if (page) { await page.close().catch(() => {}); await new Promise(r => setTimeout(r, 3000)); }
    openedAt = Date.now();
    page = await ctx.newPage(); pages[port] = page; if (port === 9334 || !axPage) axPage = page;
    page.on('websocket', ws => {
      if (!/socials-ws/.test(ws.url())) return;
      log('axiom socials-ws open', port);
      ws.on('framereceived', f => { lastAxiomFrame = lastFrame[port] = Date.now(); onAxiomFrame(String(f.payload)).catch(e => log('frame err', e.message)); });
      ws.on('close', () => log('axiom socials-ws closed', port));
    });
    await page.goto('https://axiom.trade/pulse', { waitUntil: 'domcontentloaded' });
    await page.evaluate(() => { window.name = 'vipwatch'; }).catch(() => {});
    await page.waitForTimeout(6000);
    const l = page.getByText('My List', { exact: true }); let vis = false;
    for (let i = 0; i < await l.count(); i++) if (await l.nth(i).isVisible()) vis = true;
    // the footer's X button (aria-label "Social Tracker") opens the tracker that streams the list; old fixed spot as fallback
    if (!vis) await page.locator('button[aria-label="Social Tracker"]').first().click({ timeout: 8000 }).catch(() => page.mouse.click(241, 983).catch(() => {}));
    lastFrame[port] = Date.now();
  };
  await open();
  setInterval(async () => { if (Date.now() - lastFrame[port] > 10 * 60e3) { log('axiom', port, 'quiet 10 min, reopening'); await open().catch(e => log('reopen err', e.message)); } }, 60e3);
  // A Pulse tab left open swells (0.7 GB when new, 2.6 GB after two days), so each is opened again once a day, in the hour with the
  // fewest posts, never both at once (about 7 seconds without reading). The file data/renew-<port> asks for it now.
  const askFile = path.join(DIR, 'renew-' + port), hour = port === 9334 ? 6 : 7;
  let renewing = false;
  setInterval(async () => {
    const asked = fs.existsSync(askFile);
    if (renewing || (!asked && !(new Date().getUTCHours() === hour && Date.now() - openedAt > 12 * 3600e3))) return;
    renewing = true;
    try { if (asked) fs.unlinkSync(askFile); await open(); log('axiom', port, 'tab renewed', asked ? '(asked)' : '(daily)'); }
    catch (e) { log('axiom', port, 'renewal failed, the 10 min check opens it again:', e.message.split('\n')[0]); }
    finally { renewing = false; }
  }, 15e3);
  const bye = async () => { await page?.close().catch(() => {}); process.exit(0); };
  process.on('SIGINT', bye); process.on('SIGTERM', bye);
}

// ---------- follow-up market checks ----------
// ---------- VIP win cases ----------
// Every alert of the last 24 h is priced every 2 min (DexScreener, one batched call). A new high goes to the backend, and the first time
// it reaches 2x, 5x, 10x the alert's market cap is written to vip-cases.jsonl: the case a win post would be made of. Nothing goes to
// Telegram (owner 2026-12-28).
const WIN_STEPS = [2, 5, 10];
async function vipWinCases() {
  let devs = {}; try { devs = JSON.parse(fs.readFileSync(path.join(DIR, 'devs.json'), 'utf8')); } catch {}
  const live = [...signals.values()].filter(s => s.alert && s.vip && !untracked().includes(s.who) && !devs[s.who] && Date.now() - s.at < 24 * 3600e3 && s.start?.mc > 0);
  const byChain = {};
  for (const s of live) (byChain[s.chain] ||= []).push(s);
  for (const [chain, list] of Object.entries(byChain)) {
    let best = {}; try { best = await R.dexTokens(chain, [...new Set(list.map(s => s.address))].slice(0, 30)); } catch (e) { log('wincase dex', e.message); continue; }
    for (const s of list) {
      const p = best[s.address]; if (!p || !p.traded) continue;   // a price nobody traded at is not a high
      const mc = snap(p).mc; if (!(mc > 0)) continue;
      s.peakMc = Math.max(s.peakMc || 0, mc);
      if (s.id && s.peakMc > (s.sentPeak || s.start.mc) * 1.1) { s.sentPeak = s.peakMc; toBackend('peak', { key: s.id, peakMc: s.peakMc, at: new Date().toISOString() }); }
      const x = s.peakMc / s.start.mc;
      const step = WIN_STEPS.filter(k => x >= k).pop();
      if (!step || (s.winStep || 0) >= step) continue;
      s.winStep = step;
      log('VIP CASE', '$' + s.symbol, '@' + s.who, step + 'x');
      fs.appendFileSync(path.join(DIR, 'vip-cases.jsonl'), JSON.stringify({ at: new Date().toISOString(), who: s.who, how: s.how, target: s.target || null, symbol: s.symbol, address: s.address, chain: s.chain, alertAt: new Date(s.at).toISOString(), startMc: s.start.mc, peakMc: s.peakMc, step, tweetId: s.tweetId || null }) + '\n');
    }
  }
}
async function checkMarkets() {
  const now = Date.now();
  const marks = [5, 15, 60, 240, 720].map(x => x * 60e3);
  const due = [...signals.values()].filter(s => marks.some((mk, i) => now - s.at >= mk && s.checks.length <= i));
  const byChain = {};
  for (const s of due) (byChain[s.chain] ||= []).push(s);
  for (const [chain, list] of Object.entries(byChain)) {
    for (let i = 0; i < list.length; i += 30) {
      const batch = list.slice(i, i + 30);
      try {
        const best = await R.dexTokens(chain, [...new Set(batch.map(s => s.address))]);
        for (const s of batch) { const p = best[s.address]; const c = p ? snap(p) : {}; s.checks.push({ atMin: Math.round((now - s.at) / 60e3), mc: c.mc ?? null, liq: c.liq ?? null }); }
      } catch (e) { log('dexscreener err', e.message); }
    }
  }
  fs.writeFileSync(path.join(DIR, 'signals-state.json'), JSON.stringify([...signals.values()], null, 1));
  fs.writeFileSync(path.join(DIR, 'state.json'), JSON.stringify({ at: new Date().toISOString(), signals: signals.size, ...idx, lastAxiomFrameAgoSec: Math.round((now - lastAxiomFrame) / 1000) }));
}

async function tellOwner(text) {
  if (!process.env.ADMIN_BOT_TOKEN || !process.env.ALERT_CHAT_ID) return true;   // nobody to tell
  const r = await fetch(`https://api.telegram.org/bot${process.env.ADMIN_BOT_TOKEN}/sendMessage`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ chat_id: process.env.ALERT_CHAT_ID, text }), signal: AbortSignal.timeout(10000) }).catch(() => null);
  return !!r?.ok;
}
// it keeps going down: one message, and one more once it has stayed up for half an hour
async function tellIfCrashing() {
  const F = path.join(DIR, 'starts.json'); let l = []; try { l = JSON.parse(fs.readFileSync(F, 'utf8')); } catch {}
  const now = Date.now(); l = l.filter(x => x.told || now - x.at < 6 * 3600e3); l.push({ at: now });
  const many = l.filter(x => now - x.at < 30 * 60e3).length >= 4 && !l.some(x => x.told);
  if (many && await tellOwner('⚠️ X Major Interaction: it started 4 times in 30 min, it keeps going down. Alerts are missing meanwhile.')) l[l.length - 1].told = true;
  fs.writeFileSync(F, JSON.stringify(l));
  const calm = async () => {
    if (await tellOwner('✅ X Major Interaction: back to normal, it has stayed up for 30 min.')) fs.writeFileSync(F, JSON.stringify([{ at: now }]));
    else setTimeout(calm, 60e3);
  };
  if (l.some(x => x.told)) setTimeout(calm, 30 * 60e3);
}
(async () => {
  tellIfCrashing().catch(e => log('starts', e.message));
  // signals from earlier runs keep being followed up
  try { for (const s of JSON.parse(fs.readFileSync(path.join(DIR, 'signals-state.json'), 'utf8'))) signals.set(s.who + '|' + s.address, s); } catch {}
  // an Axiom Chrome that does not come up: try again every 2 min
  const connect = async (port, n = 0) => {
    try { await axiom(port) } catch (e) {
      log('axiom', port, 'failed', e.message.split('\n')[0]);
      // account 2's Chrome can hang: it answers /json/version but never lets a client attach (seen 2026-12-15).
      // After 3 tries, close that Chrome only (its login is on disk in the profile); ensureChrome starts it again.
      if (port === 9335 && n === 2 && await cdpUp(9335)) {
        log('axiom 9335 is up but hung, restarting that Chrome');
        try { require('child_process').execSync(`powershell -NoProfile -Command "Get-CimInstance Win32_Process -Filter \\"Name='chrome.exe'\\" | Where-Object { $_.CommandLine -match '${String(process.env.AXIOM2_PROFILE || '#none#').split(/[\\/]/).pop()}' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }"`, { timeout: 20000 }); } catch {}
      }
      if (n < 15) setTimeout(() => connect(port, n + 1), 120e3); else { log('axiom', port, 'never came up, exiting for a fresh start'); process.exit(1); }
    }
  };
  await Promise.race([R.guest.start(), new Promise(r => setTimeout(r, 5000))]);
  // before the Chromes: it also covers for them while they start
  J7.start({ log, onEvent: (e, known) => onEvent(e, 'j7', known) }).catch(e => log('j7', e.message));
  OUT.start({ send: tellOwner, file: path.join(DIR, 'outage.json'), log, probes: R.probes });
  for (const port of ACCOUNTS) await connect(port);
  detectScanners(); setInterval(detectScanners, 3600e3);
  tgCommands();
  // 127.0.0.1 only: the backend's admin "delete" on the feed untracks an account the same way the Telegram button does
  // GET /profile?handle=h: the account's X profile (banner, bio, site, counts) for the feed's hover card; 6 h cache, X as a guest
  const profCache = new Map();
  const trackers = require('./trackers.cjs')({ dir: DIR, vipWhy, fixed: fixedAccounts, followers: () => followers });
  require('http').createServer((req, res) => {
    if (req.method === 'GET' && req.url === '/trackers') {
      try { res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify(trackers.list())); } catch (e) { log('trackers', e.message); res.writeHead(500).end(); }
      return;
    }
    const pm = req.method === 'GET' && /^\/profile\?handle=@?(\w{1,15})$/.exec(req.url || '');
    if (pm) {
      const h = pm[1].toLowerCase(), hit = profCache.get(h);
      const send = (p) => res.writeHead(p ? 200 : 404, { 'content-type': 'application/json' }).end(p ? JSON.stringify(p) : '');
      if (hit && Date.now() - hit.at < (hit.p ? 6 * 3600e3 : 600e3)) return send(hit.p);
      X.profileCard(h).then((p) => { profCache.set(h, { at: Date.now(), p }); if (profCache.size > 2000) profCache.delete(profCache.keys().next().value); send(p); }).catch(() => send(null));
      return;
    }
    if (req.method !== 'POST' || !['/untrack', '/nonew', '/allow'].includes(req.url)) { res.writeHead(404).end(); return; }
    let b = ''; req.on('data', d => { b += d; if (b.length > 1000) req.destroy(); });
    req.on('end', async () => {
      let h = null, j = {}; try { j = JSON.parse(b); h = String(j.handle || '').toLowerCase().replace(/^@/, ''); } catch {}
      if (!/^\w{1,15}$/.test(h || '')) { res.writeHead(400).end(); return; }
      if (req.url !== '/untrack') {
        try { if (req.url === '/nonew') trackers.setNoNew(h, j.on === true); else trackers.allow(h); log('trackers', req.url.slice(1), '@' + h, j.on ?? ''); res.writeHead(200, { 'content-type': 'application/json' }).end('{"ok":true}'); }
        catch (e) { log('trackers', req.url, '@' + h, e.message); res.writeHead(500).end(); }
        return;
      }
      const done = await untrack(h, j.by === 'dashboard' ? 'owner (dashboard)' : undefined).catch(() => []);
      res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ ok: true, removedOn: done }));
    });
  }).listen(Number(process.env.XMAJOR_PORT || 8143), '127.0.0.1').on('error', e => log('untrack server', e.message));
  // self check every 30 min; one warning per problem per 6h
  const warned = {};
  setInterval(async () => {
    const probs = [];
    for (const port of ACCOUNTS) { const ago = Date.now() - (lastFrame[port] || 0); if (ago > 20 * 60e3) probs.push('no posts from Axiom account ' + (port === 9334 ? 1 : 2) + ' for ' + (lastFrame[port] ? Math.round(ago / 60e3) + ' min' : 'ever') + ' (logged out of Axiom, or its Chrome / tab died)'); }
    probs.push(...J7.problems());
    if (health.tweets === 0) probs.push('0 posts received in the last 30 min');
    // DexScreener, X and the lookup itself have their own watch (outage.cjs), a minute at a time
    const X = R.xStats;
    if ((X.relFail + X.relLimited) >= 3 && (X.relFail + X.relLimited) > X.relOk) probs.push('X follow checks failing (' + X.relOk + ' ok, ' + X.relFail + ' failed, ' + X.relLimited + ' refused): alerts go out without the "already follows" line; X may have closed friendships/show to guests');
    log('health', JSON.stringify({ ...health, x: { ...R.xStats }, j7: J7.state.on ? J7.state.posts : 'off' }), probs.length ? 'PROBLEMS ' + probs.join(' | ') : 'ok');
    for (const k in R.xStats) R.xStats[k] = 0;
    for (const p of probs) {
      const k = p.slice(0, 20); if (warned[k] && Date.now() - warned[k] < 6 * 3600e3) continue; warned[k] = Date.now();
      try { await fetch(`https://api.telegram.org/bot${process.env.ADMIN_BOT_TOKEN}/sendMessage`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ chat_id: process.env.ALERT_CHAT_ID, text: '⚠️ X Major Interaction: ' + p }), signal: AbortSignal.timeout(10000) }); } catch {}
    }
    for (const k of Object.keys(health)) health[k] = 0;
    J7.state.posts = 0;
  }, 30 * 60e3);
  setInterval(() => checkMarkets().catch(e => log('check err', e.message)), 30e3);
  setInterval(() => vipWinCases().catch(e => log('wincase err', e.message)), 120e3);
  // hourly: add tokens our traders touched since the last pass (only unchecked ones are fetched)
  setInterval(() => { const cp = require('child_process').spawn(process.execPath, [path.join(__dirname, 'build-index.cjs')], { stdio: 'ignore' }); cp.on('exit', () => { idx = R.loadIndex(); }); }, 3600e3);
  // daily: rotate the Axiom list (hot accounts from the last 72h in, dead weight out); checked hourly
  // one account at a time (the second waits for the first), each at most once per 20h
  let rotating = false;
  const rotateIfDue = async () => {
    if (rotating) return; rotating = true;
    try {
      for (const port of ACCOUNTS) {
        let last = 0;
        try { for (const l of fs.readFileSync(path.join(DIR, 'rotation.jsonl'), 'utf8').trim().split(/\r?\n/)) { const o = JSON.parse(l); if (o.apply && (o.port || 9334) === port) last = Math.max(last, Date.parse(o.at)); } } catch {}
        if (Date.now() - last < 20 * 3600e3) continue;
        log('rotating axiom list', port);
        await new Promise(ok => { const cp = require('child_process').spawn(process.execPath, [path.join(__dirname, 'rotate.cjs'), '--apply', '--cdp', String(port)], { stdio: 'ignore' }); cp.on('exit', (c) => { log('rotation done', port, c); ok(); }); });
      }
    } finally { rotating = false; }
  };
  setInterval(rotateIfDue, 3600e3);
  log('vipwatch running; index', JSON.stringify(idx), 'signals carried', signals.size);
})();
