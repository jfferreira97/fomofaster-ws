// Shared by run.cjs (live) and backtest.cjs: post -> tokens of EXISTING projects it points at.
// Ways a post points at a project: its CA, the project's X account (reply/quote/RT/mention/link), its website.
const fs = require('fs');
const path = require('path');
const https = require('https');
const zlib = require('zlib');
const X = require('./xguest.cjs');
const OUT = require('./outage.cjs');
const DIR = path.join(__dirname, 'data');

const SOL_CA = /\b[1-9A-HJ-NP-Za-km-z]{32,44}\b/g;
const EVM_CA = /\b0x[a-fA-F0-9]{40}\b/g;
const GENERIC = /(^|\.)(x\.com|twitter\.com|t\.co|t\.me|youtube\.com|youtu\.be|github\.com|medium\.com|linktr\.ee|pump\.fun|dexscreener\.com|dextools\.io|birdeye\.so|gmgn\.ai|axiom\.trade|trib\.al|bit\.ly|google\.com|wikipedia\.org|reddit\.com|instagram\.com|tiktok\.com|substack\.com|apple\.com|amazon\.com|nytimes\.com|bloomberg\.com|reuters\.com|cnbc\.com|foxnews\.com|cnn\.com|wsj\.com|ft\.com|polymarket\.com|kalshi\.com|coinbase\.com|binance\.com|robinhood\.com|grok\.com|openai\.com|anthropic\.com|cloudflare\.com|pages\.dev|vercel\.app|netlify\.app|github\.io|gitbook\.io|notion\.site|tree\.news|coindesk\.com|cointelegraph\.com|theblock\.co|decrypt\.co|x\.ai|tesla\.com|spacex\.com|whitehouse\.gov|truthsocial\.com|rumble\.com|twitch\.tv|kick\.com|discord\.gg|discord\.com|linkedin\.com|facebook\.com|threads\.net|bsky\.app|forms\.gle|calendly\.com|zora\.co|bags\.fm|believe\.app|fomo\.family|bonk\.fun|letsbonk\.fun|four\.meme|clanker\.world|flaunch\.gg|jup\.ag|raydium\.io|meteora\.ag|solscan\.io|basescan\.org|etherscan\.io|bscscan\.com|bullx\.io|t\.ly|tinyurl\.com|lnkd\.in|ow\.ly|buff\.ly|dlvr\.it)$/i;

let handles = {}, domains = {};
function loadIndex() {
  try { handles = JSON.parse(fs.readFileSync(path.join(DIR, 'handle-index.json'), 'utf8')); } catch {}
  try { domains = JSON.parse(fs.readFileSync(path.join(DIR, 'domain-index.json'), 'utf8')); } catch {}
  return { handles: Object.keys(handles).length, domains: Object.keys(domains).length };
}
loadIndex();

// DexScreener allows ~300 req/min per IP; a burst gets the whole IP blocked for minutes (Cloudflare 1015 / 429).
// Back off on any 429 (1 min, doubling up to 15). Live search keeps to 150/min (half the limit) so token lookups never starve:
// past that a search waits its turn (up to 90 s) instead of being dropped.
// fetch() closes a connection after 4 quiet seconds and the next lookup pays for a new one: these stay open
const dexAgent = new https.Agent({ keepAlive: true, maxSockets: 24, noDelay: true });
function getOpen(url, ms, again = true) {
  return new Promise((ok, no) => {
    const q = https.get(url, { agent: dexAgent, signal: AbortSignal.timeout(ms), headers: { accept: 'application/json', 'accept-encoding': 'gzip', 'user-agent': 'node' } }, (r) => {
      const l = []; r.on('data', d => l.push(d)); r.on('error', no);
      r.on('end', () => { try { const b = Buffer.concat(l); ok({ status: r.statusCode, body: (r.headers['content-encoding'] === 'gzip' ? zlib.gunzipSync(b) : b).toString('utf8') }); } catch (e) { no(e); } });
    });
    // an open connection the other side had just closed: once more, on a new one
    q.on('error', e => (again && q.reusedSocket && e.code === 'ECONNRESET' ? getOpen(url, ms, false).then(ok, no) : no(e)));
  });
}
let blockedUntil = 0, backoff = 60e3; const searchTimes = [];
async function dex(url, ms) {
  try { const v = await dexAsk(url, ms); OUT.ok('dex'); return v; } catch (e) { OUT.fail('dex', e); throw e; }
}
async function dexAsk(url, ms) {
  if (Date.now() < blockedUntil) throw new Error('dexscreener backoff');
  const r = await getOpen(url, ms);
  if (r.status === 429 || r.status === 403) { blockedUntil = Date.now() + backoff; backoff = Math.min(backoff * 2, 15 * 60e3); throw new Error('dexscreener ' + r.status); }
  if (r.status >= 500) throw new Error('dexscreener ' + r.status);
  backoff = 60e3;
  return JSON.parse(r.body);
}
const norm = (a) => (/^0x/i.test(a) ? a.toLowerCase() : a);
// the lookup and the check right after it ask for the same coin: within 2 s that is one question
const justAsked = new Map();
function keepAsked(k, p) {
  justAsked.set(k, { at: Date.now(), p });
  p.catch(() => justAsked.delete(k)); setTimeout(() => { if (justAsked.get(k)?.p === p) justAsked.delete(k); }, 2000).unref();
  return p;
}
function dexTokens(chain, addrs) {
  const k = chain + '|' + addrs.join(','), c = justAsked.get(k); if (c && Date.now() - c.at < 2000) return c.p;
  return keepAsked(k, askTokens(chain, addrs));
}
// A pool nobody trades in keeps the price of its last trade for years ($MEOW, 2026-12-28: a pool from 2024 with no money in it said $17.4M for a
// coin worth $15K). So the price comes from the pools that traded in the last hour, the one with the most liquidity among them. Without
// one the price is only an estimate (traded: false) and must never count as a high. Liquidity and age stay those of the most liquid pool.
const MIN_VOL_1H = 500;
function pickPool(pools) {
  const liq = (p) => p.liquidity?.usd || 0, most = (l) => l.reduce((b, p) => (b && liq(b) >= liq(p) ? b : p), null);
  const main = most(pools), live = most(pools.filter(p => (p.volume?.h1 || 0) >= MIN_VOL_1H && (p.marketCap || p.fdv) > 0));
  if (!main) return null;
  if (!live) return { ...main, traded: false };
  return { ...main, marketCap: live.marketCap, fdv: live.fdv, priceUsd: live.priceUsd, volume: live.volume, traded: true };
}
async function askTokens(chain, addrs) {
  if (addrs.length !== 1) return askDex(chain, addrs);
  let out = {}, err = null;
  try { out = await askDex(chain, addrs); } catch (e) { err = e; }
  if (out[norm(addrs[0])]) return out;
  const p = await pumpCoin(addrs[0]).catch(() => null);
  if (p && p.chainId === chain) return { [norm(addrs[0])]: p };
  if (err) throw err;
  return out;
}
// DexScreener lists a coin some time after its launch, and many that stay on the curve never. pump.fun's own search has a coin one second
// after it is made, on every network it serves: asked only for what DexScreener does not have, and answered in the same shape.
// A wallet or an unknown address gives null.
const PUMP_CHAIN = { 1: 'ethereum', 56: 'bsc', 196: 'xlayer', 999: 'hyperevm', 4663: 'robinhood', 8453: 'base', 57073: 'ink' };
const PUMP_PER_MIN = 60, pumpAsked = [], pumpNow = new Map();
function pumpCoin(ca) {
  const k = norm(ca), kept = pumpNow.get(k); if (kept) return kept;   // the lookup and its check, or three networks at once: one question
  const p = askPump(k); pumpNow.set(k, p); setTimeout(() => pumpNow.delete(k), 2000).unref();
  return p;
}
async function askPump(ca) {
  return (await pumpSearch(ca, 3)).find((c) => c.baseToken.address === ca) || null;
}
// coins as DexScreener would describe them; networks we do not know are left out
async function pumpSearch(q, limit) {
  const now = Date.now();
  while (pumpAsked.length && now - pumpAsked[0] > 60e3) pumpAsked.shift();
  if (pumpAsked.length >= PUMP_PER_MIN) return [];
  pumpAsked.push(now);
  const r = await getOpen('https://frontend-api-v3.pump.fun/coins/search-v2?searchTerm=' + encodeURIComponent(q) + '&limit=' + limit + '&offset=0&includeNsfw=true', 4000);
  if (r.status !== 200) return [];
  const j = JSON.parse(r.body), out = [];
  for (const c of Array.isArray(j) ? j : []) {
    const id = String(c.chain_id || ''), chainId = id.startsWith('solana') ? 'solana' : PUMP_CHAIN[id.split(':')[1]], vol = c.volume_1h_usd || 0;
    if (!chainId || !c.mint || !(c.usd_market_cap > 0)) continue;
    const address = norm(String(c.mint));
    out.push({ chainId, baseToken: { address, symbol: c.symbol || address.slice(0, 6), name: c.name || null }, marketCap: c.usd_market_cap, priceUsd: c.price_usd,
      liquidity: { usd: c.complete ? c.canonical_pool_liquidity_usd || 0 : 0 }, volume: { h1: vol }, pairCreatedAt: c.created_timestamp, traded: vol >= MIN_VOL_1H,
      info: { socials: c.twitter ? [{ type: 'twitter', url: c.twitter }] : [], websites: c.website ? [{ url: c.website }] : [] }, via: 'pump.fun' });
  }
  return out;
}
async function askDex(chain, addrs) {
  const ps = await dex(`https://api.dexscreener.com/tokens/v1/${chain}/${addrs.join(',')}`, 10000);
  const pools = {};
  for (const p of Array.isArray(ps) ? ps : []) { const a = p.baseToken?.address && norm(p.baseToken.address); if (a) (pools[a] ||= []).push(p); }
  return Object.fromEntries(Object.entries(pools).map(([a, l]) => [a, pickPool(l)])); // keyed by normalised address
}
async function lookupCa(ca) {
  const chains = ca.startsWith('0x') ? ['base', 'bsc', 'ethereum'] : ['solana'];
  const rs = chains.map(c => dexTokens(c, [ca]).then(b => (b[norm(ca)] ? { chain: c, p: b[norm(ca)] } : null)).catch(() => null));
  for (const r of rs) { const v = await r; if (v) return v; }   // asked at once, taken in this order: a later chain is not waited for
  return null;
}
async function casIn(text) {
  const found = [...new Set([...(String(text).match(SOL_CA) || []), ...(String(text).match(EVM_CA) || []).map(norm)])];
  const rs = await Promise.all(found.map(ca => lookupCa(ca).then(r => (r ? { chain: r.chain, address: norm(ca), symbol: r.p.baseToken.symbol } : null))));
  return rs.filter(Boolean);
}
// The same for an account's bio, on any chain: a bio with a CA on another chain used to be found only through the account's posts or a search.
async function casInBio(text) {
  const evm = [...new Set((String(text).match(EVM_CA) || []).map(norm))];
  const [sol, other] = await Promise.all([casIn(String(text).replace(EVM_CA, ' ')), Promise.all(evm.map(anyChain))]);
  return [...sol, ...other.filter(Boolean)];
}
async function anyChain(ca) {
  let ps = []; try { ps = (await dex('https://api.dexscreener.com/latest/dex/tokens/' + ca, 6000)).pairs || []; } catch {}
  const mine = ps.filter(p => p.baseToken?.address && norm(p.baseToken.address) === ca);
  const rank = (p) => { const i = ['base', 'bsc', 'ethereum'].indexOf(p.chainId); return i < 0 ? 9 : i; };
  const first = mine.sort((x, y) => rank(x) - rank(y) || (y.liquidity?.usd || 0) - (x.liquidity?.usd || 0))[0];
  if (!first) { const p = await pumpCoin(ca).catch(() => null); return p && { chain: p.chainId, address: ca, symbol: p.baseToken.symbol }; }
  const b = pickPool(mine.filter(p => p.chainId === first.chainId));
  keepAsked(b.chainId + '|' + ca, Promise.resolve({ [ca]: b }));   // the check that follows needs these same market numbers
  return { chain: b.chainId, address: ca, symbol: b.baseToken.symbol };
}
const hostOf = (u) => { try { const h = new URL(/^https?:/i.test(u) ? u : 'https://' + u).hostname.toLowerCase().replace(/^www\./, ''); return GENERIC.test(h) ? null : h; } catch { return null; } };

// Copycat coins list the real project's X or site, and many are made BEFORE the real one, while people wait for its launch. So neither the
// oldest nor the biggest alone is the answer: the one picked is the oldest already worth WORTH_IT, and the biggest when none is.
// Measured 2026-12-30 on 100 projects whose bio names their coin and whose X other coins list too: this 97-98 right, the oldest 70.
// A copy made after the real coin passed WORTH_IT cannot win, whatever it is pumped to. The caller still checks the name (owns, run.cjs).
const WORTH_IT = 20e3;
function pickReal(list) {
  const by = new Map();
  for (const t of list) { const k = norm(t.address), o = by.get(k); by.set(k, o ? { ...o, ...t, created: Math.min(o.created || Infinity, t.created || Infinity) } : t); }
  const u = [...by.values()], age = (t) => t.created || Infinity;
  if (u.length <= 1) return u;
  const worth = u.filter(t => (t.mc || 0) >= WORTH_IT);
  const best = worth.length ? worth.reduce((a, b) => (age(b) < age(a) ? b : a)) : u.reduce((a, b) => ((b.mc || 0) > (a.mc || 0) ? b : a));
  return [{ ...best, among: u.length, sure: worth.length > 0 }];
}
// Every coin on pump.fun's search that lists this X account or site as its own, with its real creation time (a coin that left the curve has a
// newer pool). It only completes a list that already has a coin: a project with no known coin is not looked for here. Never waited for long.
const claimsCache = new Map(), CLAIMS_WAIT = 600;
function claimsOf(kind, label, words) {
  const inTime = (p) => Promise.race([p, new Promise(ok => setTimeout(() => ok([]), CLAIMS_WAIT))]);
  const key = kind + label, hit = claimsCache.get(key); if (hit && Date.now() - hit.at < 60e3) return inTime(hit.p);
  const mine = (c) => (kind === 'x' ? xOf(c).includes(label) : sitesOf(c).some(x => x === label || regDom(x) === regDom(label)));
  const p = Promise.all([...new Set(words.filter(Boolean).map(w => String(w).toLowerCase()))].slice(0, 3).map(w => pumpSearch(w, 50).catch(() => [])))
    .then(l => l.flat().filter(mine).map(c => ({ chain: c.chainId, address: c.baseToken.address, symbol: c.baseToken.symbol, liq: c.liquidity.usd, mc: c.marketCap, created: c.pairCreatedAt })));
  claimsCache.set(key, { at: Date.now(), p }); if (claimsCache.size > 500) claimsCache.delete(claimsCache.keys().next().value);
  return inTime(p);
}
// the index's numbers are hours old: the coins of one place are priced again together, one question per network
async function priced(list) {
  const nets = {}; for (const t of list) (nets[t.chain] ||= []).push(t);
  return (await Promise.all(Object.entries(nets).map(async ([chain, l]) => {
    const got = await dexTokens(chain, l.slice(0, 30).map(t => t.address)).catch(() => ({}));
    // a pool with no money and no trades keeps an old price: that is no worth
    return l.map(t => { const a = norm(t.address), p = got[a]; if (!p) return t; keepAsked(chain + '|' + t.address, Promise.resolve({ [a]: p }));   // the check that follows asks for this same coin
      const liq = p.liquidity?.usd || 0; return { ...t, liq, mc: p.traded || p.via || liq >= 1000 ? p.marketCap || p.fdv || 0 : 0 }; });
  }))).flat();
}
// pump.fun's search takes ~0.15 s. It is waited for only while no known coin is worth WORTH_IT: past that, only an older coin that is also
// worth it could win, and those are in the index already.
async function pickKnown(kind, label, list, live) {
  if (!list.length || !live) return pickReal(list);
  const ask = () => claimsOf(kind, label, [...termsFor(kind === 'x' ? label : regDom(label).split('.')[0]).slice(0, 2), list[0].symbol]);
  if (!list.some(t => (t.mc || 0) >= WORTH_IT)) ask();   // likely needed: asked next to the prices
  const now = await priced(list), best = pickReal(now);
  if (now.some(t => (t.mc || 0) >= WORTH_IT)) return best;
  const others = await ask();
  return others.length ? pickReal([...now, ...others]) : best;
}

// Live lookup for projects outside our index (tokens our traders never touched): DexScreener search by the
// handle / site name / X display name, then keep only tokens whose OWN metadata lists exactly that @ or site.
let profileFn = null; // run.cjs plugs in the X profile reader (display name)
const setProfileFn = (f) => { profileFn = f; };
const liveCache = new Map();
const xOf = (p) => (p.info?.socials || []).map(s => String(s.url || '')).map(u => (/(?:x|twitter)\.com\/([A-Za-z0-9_]{1,15})\/?(?:[?#].*)?$/i.exec(u) || [])[1]).filter(Boolean).map(h => h.toLowerCase());
const sitesOf = (p) => (p.info?.websites || []).map(w => hostOf(w.url)).filter(Boolean);
const igOf = (p) => (p.info?.socials || []).map(s => String(s.url || '')).map(u => (/instagram\.com\/([A-Za-z0-9_.]{1,30})\/?(?:[?#].*)?$/i.exec(u) || [])[1]).filter(Boolean).map(h => h.toLowerCase());
const regDom = (h) => h.split('.').slice(-2).join('.');
const SEARCH_PER_MIN = 150;
async function dexSearch(q) {
  const t0 = Date.now();
  for (;;) {
    while (searchTimes.length && Date.now() - searchTimes[0] > 60e3) searchTimes.shift();
    if (searchTimes.length < SEARCH_PER_MIN) break;
    if (Date.now() - t0 > 90e3) throw new Error('search budget');
    await new Promise(res => setTimeout(res, searchTimes[0] + 60e3 - Date.now() + 50));
  }
  searchTimes.push(Date.now());
  return (await dex('https://api.dexscreener.com/latest/dex/search?q=' + encodeURIComponent(q), 6000)).pairs || [];
}
function termsFor(label, extra = []) {
  const t = new Set();
  const l = String(label).toLowerCase().replace(/^_+|_+$/g, '');
  if (l.length >= 3) t.add(l);
  const stripped = l.replace(/_/g, '').replace(/(on)?(sol|solana|coin|token|official|app|hq|labs|eth|base|xyz|fun|ai)$/, '');
  if (stripped.length >= 3) t.add(stripped);
  for (const w of l.split('_')) if (w.length >= 4) t.add(w);
  for (const e of extra) { const x = String(e || '').replace(/[^\p{L}\p{N} ]/gu, ' ').trim(); if (x.length >= 3 && x.length <= 30) t.add(x.toLowerCase()); }
  return [...t].slice(0, 3);
}
// late: a promise of more search words (the account's display name), searched when it comes while the first ones already run
async function liveSearch(key, terms, match, src, late = null, place = null) {
  const hit = liveCache.get(key); if (hit && Date.now() - hit.at < (hit.c.length ? 30 : 10) * 60e3) return hit.c;
  if (searching.has(key)) return searching.get(key);
  const p = searchNow(key, terms, match, src, late, place).finally(() => searching.delete(key)); searching.set(key, p); return p;
}
const searching = new Map();   // the same search asked twice at once is one
async function searchNow(key, terms, match, src, late, place) {
  let failed = false;
  const others = place ? claimsOf(place[0], place[1], [terms[0]]) : [];   // starts now, next to the search
  const ask = (l) => Promise.all(l.map(q => dexSearch(q).catch(() => { failed = true; return []; })));
  const pairs = (await Promise.all([ask(terms), late ? late.then(l => ask(l.filter(q => !terms.includes(q)))) : []])).flat(2).filter(match);
  const found = pairs.map(p => { const liq = p.liquidity?.usd || 0; return { chain: p.chainId, address: norm(p.baseToken.address), symbol: p.baseToken.symbol, liq, mc: liq >= 1000 || (p.volume?.h1 || 0) >= MIN_VOL_1H ? p.marketCap || p.fdv || 0 : 0, created: p.pairCreatedAt }; });
  // waited for under the same rule as in pickKnown
  const c = pickReal(!found.length || found.some(t => t.mc >= WORTH_IT) ? found : [...found, ...await others])
    .map(t => ({ ...t, src }));
  if (!failed || c.length) liveCache.set(key, { at: Date.now(), c });
  return c;
}

// The account's pinned post and recent posts, read without login and without the bot account: devs often keep the
// CA in the pinned post, a pump.fun / dexscreener link, or "ca ↓" + the CA on the next line, not in the bio.
// X rate-limits this per IP: one read per account per 6 h, and a 429 pauses all reads (15 min, doubling up to 2 h).
const xStats = { pinOk: 0, pinFail: 0, pinLimited: 0, tlOk: 0, tlLimited: 0, relOk: 0, relFail: 0, relLimited: 0 }; // per 30 min, reset by run.cjs's health line
const tlCache = new Map(); let tlBlockedUntil = 0, tlBackoff = 15 * 60e3;
const UA = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36';
// First choice: X's own GraphQL as a guest (user.timeline, xguest.cjs, same as the pinned read below): ~100 recent posts, no 429s seen.
// The embed timeline (syndication) is only the fallback: it rate-limits this IP almost at once.
async function timeline(h, id) {
  const c = tlCache.get(h); if (c && Date.now() - c.at < 6 * 3600e3) return c.v;
  if (id) {
    try {
      const t = await X.timeline(id, 20);
      const v = (t?.list || []).map(x => ({ author: String(x.tweetBy?.userName || '').toLowerCase(), ms: Date.parse(x.createdAt) || 0,
        text: [x.fullText || '', ...(x._raw?.legacy?.entities?.urls || []).map(u => u.expanded_url || ''), ...(x.entities?.urls || []), x.quoted?.fullText || ''].join(' '), site: null }));
      xStats.tlOk++; tlCache.set(h, { at: Date.now(), v }); return v;
    } catch (e) { if (/429|rate/i.test(String(e?.message || e?.status || e))) xStats.tlLimited++; }
  }
  if (Date.now() < tlBlockedUntil) return null;
  try {
    const r = await fetch('https://syndication.twitter.com/srv/timeline-profile/screen-name/' + encodeURIComponent(h), { headers: { 'user-agent': UA }, signal: AbortSignal.timeout(10000) });
    if (r.status === 429) { xStats.tlLimited++; tlBlockedUntil = Date.now() + tlBackoff; tlBackoff = Math.min(tlBackoff * 2, 2 * 3600e3); return null; }
    if (!r.ok) { tlCache.set(h, { at: Date.now(), v: [] }); return []; }
    tlBackoff = 15 * 60e3;
    const m = /<script id="__NEXT_DATA__"[^>]*>([\s\S]*?)<\/script>/.exec(await r.text());
    const es = m ? JSON.parse(m[1])?.props?.pageProps?.timeline?.entries || [] : [];
    const v = es.map(e => e?.content?.tweet).filter(Boolean).map(t => ({
      author: String(t.user?.screen_name || '').toLowerCase(), ms: Date.parse(t.created_at) || 0,
      text: [t.full_text || t.text || '', ...(t.entities?.urls || []).map(u => u.expanded_url || ''), t.quoted_status?.full_text || ''].join(' '),
      site: t.user?.entities?.url?.urls?.[0]?.expanded_url || null,
    }));
    xStats.tlOk++; tlCache.set(h, { at: Date.now(), v }); return v;
  } catch { return null; }
}
const INVISIBLE = /[​-‏⁠﻿]/g;
// dexscreener / birdeye / gmgn links can carry a PAIR address, not the token's: ask DexScreener what that pair trades
async function casLoose(text) {
  text = String(text).replace(INVISIBLE, '');
  const out = await casIn(text);
  if (out.length) return out;
  for (const m of text.matchAll(/dexscreener\.com\/solana\/([1-9A-HJ-NP-Za-km-z]{32,44})/gi)) {
    const t = await pairToken(m[1]); if (t) out.push(t);
  }
  return out;
}
async function pairToken(addr) {
  try { const p = (await dex('https://api.dexscreener.com/latest/dex/pairs/solana/' + addr, 8000)).pairs?.[0]; return p?.baseToken?.address ? { chain: 'solana', address: p.baseToken.address, symbol: p.baseToken.symbol } : null; } catch { return null; }
}
// The REAL pinned post: X's own GraphQL as a logged-out guest (rettiwt-api, github.com/Rishikant181/Rettiwt-API), no account
// involved. user.details gives legacy.pinned_tweet_ids_str + the profile website; tweet.details the post's text and links.
const pinCache = new Map(), detCache = new Map(); let pinBlockedUntil = 0;
// the account's X details (id, profile website, pinned post ids), shared by everything that needs them: one read per account per 6 h
function userDetails(h) {
  const c = detCache.get(h); if (c && Date.now() - c.at < 6 * 3600e3) return c.p;
  const p = (async () => {
    if (Date.now() < pinBlockedUntil) return null;
    try { return (await X.details(h)) || null; }
    catch (e) { const lim = /429|rate/i.test(String(e?.message || e?.status || e)); if (lim) { xStats.pinLimited++; pinBlockedUntil = Date.now() + 15 * 60e3; } else xStats.pinFail++; detCache.delete(h); return null; }
  })();
  detCache.set(h, { at: Date.now(), p }); return p;
}
// the account's bio with its real links in place of t.co
function bioOfUser(u) {
  const leg = u?._raw?.legacy || {}; let s = u?.description || leg.description || '';
  for (const x of leg.entities?.description?.urls || []) if (x.url && (x.expanded_url || x.display_url)) s = s.split(x.url).join(x.expanded_url || x.display_url);
  return s;
}
// the same facts the tracker's profile lookup gives, from X itself; null when X does not answer
async function xUser(h) {
  const u = await userDetails(String(h).toLowerCase()), leg = u?._raw?.legacy || {};
  if (!u || !(u.userName || leg.screen_name)) return null;
  return { userName: u.userName || leg.screen_name, name: u.fullName || leg.name || '', followers: u.followersCount ?? leg.followers_count ?? null, description: bioOfUser(u), bioDescription: bioOfUser(u) };
}
const siteOfUser = (u) => u?._raw?.legacy?.entities?.url?.urls?.[0]?.expanded_url || null;
async function pinnedOf(h) {
  const c = pinCache.get(h); if (c && Date.now() - c.at < 6 * 3600e3) return c.v;
  const u = await userDetails(h); if (!u) return null;
  const v = { id: u.id || null, site: siteOfUser(u), texts: [] };
  // both pinned posts at once
  const ts = await Promise.all((u.pinnedTweets || []).slice(0, 2).map(id => X.tweet(id).catch(() => null)));
  for (const t of ts) {
    if (!t) continue;
    const urls = (t._raw?.legacy?.entities?.urls || []).map(x => x.expanded_url || '');
    v.texts.push([t.fullText || '', ...urls, ...(t.entities?.urls || []), t.quoted?.fullText || ''].join(' '));
  }
  xStats.pinOk++; pinCache.set(h, { at: Date.now(), v }); return v;
}
async function timelineCas(h) {
  // the recent posts are read as soon as the account id is known, alongside the pinned posts, not after them
  const tlP = userDetails(h).then(u => timeline(h, u?.id || null));
  const pin = await pinnedOf(h);
  const tagsIn = (texts) => texts.flatMap(t => (t.match(/\$[A-Za-z][A-Za-z0-9]{1,9}\b/g) || []).map(s => s.slice(1).toLowerCase()));
  const pinTags = tagsIn(pin?.texts || []);
  if (pin?.texts.length) { const c = await casLoose(pin.texts.join(' ')); if (c.length) return { cas: c.slice(0, 2).map(t => ({ ...t, src: 'pinned-ca' })), site: pin.site, tags: pinTags }; }
  const tl = await tlP; if (!tl || !tl.length) return { cas: [], site: pin?.site || null, tags: pinTags };
  const own = tl.filter(t => t.author === h);
  const site = pin?.site || own.find(t => t.site)?.site || null;
  const tags = [...new Set([...pinTags, ...tagsIn(own.slice(0, 20).map(t => t.text))])];
  // no guest answer: X's embed timeline lists the pinned post first, out of date order
  const pinned = !pin && tl.length > 1 && tl[0].author === h && tl[0].ms && tl[0].ms < tl[1].ms ? tl[0] : null;
  if (pinned) { const c = await casLoose(pinned.text); if (c.length) return { cas: c.slice(0, 2).map(t => ({ ...t, src: 'pinned-ca' })), site, tags }; }
  // recent own posts: one CA (or one CA said 2+ times) is the account's coin; an account posting many CAs is a caller, not a dev
  const n = new Map();
  for (const t of own.slice(0, 20)) for (const ca of new Set(t.text.replace(INVISIBLE, '').match(SOL_CA) || [])) n.set(ca, (n.get(ca) || 0) + 1);
  const ranked = [...n.entries()].sort((a, b) => b[1] - a[1]);
  const pick = ranked.length === 1 ? ranked[0][0] : ranked.length >= 2 && ranked.length <= 3 && ranked[0][1] >= 2 && ranked[0][1] > (ranked[1]?.[1] || 0) ? ranked[0][0] : null;
  if (pick) { const c = (await casIn(pick)).concat((await pairToken(pick)) || []).slice(0, 1); if (c.length) return { cas: c.map(t => ({ ...t, src: 'timeline-ca' })), site, tags }; }
  return { cas: [], site, tags };
}

// A roundup naming 40+ accounts would fire ~4 X reads + ~3 searches per unknown account at once: run at most 6 accounts
// at a time, the rest queue behind them (each still alerts as soon as its own lookup ends).
const LIVE_MAX = 6; let liveRunning = 0; const liveQueue = [];
async function liveSlot(fn) {
  if (liveRunning >= LIVE_MAX) await new Promise(res => liveQueue.push(res));
  liveRunning++;
  try { return await fn(); } finally { liveRunning--; const next = liveQueue.shift(); if (next) next(); }
}
const LEARNED_F = path.join(DIR, 'learned-handles.json');
const learned = (() => { try { return JSON.parse(fs.readFileSync(LEARNED_F, 'utf8')); } catch { return {}; } })();
// given: the account's profile when the feed sent it along (a follow does)
async function byHandle(h, live = true, given = null) {
  h = String(h).toLowerCase();
  if (!live || handles[h]?.length) return (await pickKnown('x', h, handles[h] || [], live)).map(t => ({ ...t, src: 'token-x' }));
  const kept = learned[h]; if (kept && Date.now() - kept.at < 3 * 86400e3) return kept.c;
  const c = await liveSlot(() => byHandleLive(h, given));
  if (c.length && c.every(t => !t.among || t.sure)) {   // a pick among coins still worth little may change
    learned[h] = { at: Date.now(), c };
    for (const [k, v] of Object.entries(learned)) if (Date.now() - v.at > 3 * 86400e3) delete learned[k];
    try { fs.writeFileSync(LEARNED_F, JSON.stringify(learned)); } catch {}
  }
  return c;
}
// the token's own metadata must name that account: its X link, or (when its X link is a community, as on $HeavyPulp:
// a big account replied to a brand, the coin lists an X community + the brand's site + its instagram) its own
// website's name or its instagram handle equal to the handle
function ownsFor(h) {
  const flat = (x) => String(x || '').toLowerCase().replace(/[^a-z0-9]/g, '');
  return (p) => xOf(p).includes(h)
    || (flat(h).length >= 5 && (sitesOf(p).some(s => flat(regDom(s).split('.')[0]) === flat(h)) || igOf(p).some(i => flat(i) === flat(h) || flat(i) === 'the' + flat(h))));
}
async function byHandleLive(h, given = null) {
  // Every source starts at once (bio, pinned + recent posts, the profile website, the name search); the answer is still taken in
  // order of strength. One after the other they took ~2 s for a new account found by its profile website.
  const owns = ownsFor(h);
  // the bio comes from X itself and from the tracker: X's answer settles it, the tracker's is used when it has a CA first or X gives none
  const profP = profileFn ? Promise.resolve().then(() => profileFn(h)).catch(() => null) : Promise.resolve(null);
  const ownP = xUser(h).catch(() => null);
  const cas = async (u) => (u ? casInBio([u.description, u.bioDescription].join(' ')) : []);
  const bioP = new Promise((ok) => {
    const fromX = ownP.then(u => (u ? cas(u) : null)).catch(() => null), fromTracker = profP.then(cas).catch(() => []);
    fromX.then(l => (l ? ok(l) : fromTracker.then(ok)));
    for (const p of [fromTracker, cas(given).catch(() => [])]) p.then(l => { if (l.length) ok(l); });
  });
  const anyProf = ownP.then(u => u || profP);
  const tlP = timelineCas(h);
  if (given?.site) byDomainLive(given.site, true).catch(() => {});   // its search is then already running when X confirms the site
  const siteP = userDetails(h).then(u => { const s = siteOfUser(u); return s ? byDomainLive(s, true).then(l => ({ s, l })) : null; }).catch(() => null);
  const nameP = liveSearch('h:' + h, termsFor(h), owns, 'search-x', anyProf.then(p => termsFor(h, [p?.name || null])), ['x', h]).catch(() => []);
  // a CA in the account's own bio is the strongest live link
  const bioCa = (await bioP).map(t => ({ ...t, src: 'bio-ca' }));
  if (bioCa.length) return bioCa.slice(0, 2);
  // then its pinned / recent posts, and the website on its profile. The profile website's coin, found before the posts are read,
  // does not wait for them (the coin must list that site, so it is the account's): @centrifuge took 1.3 s that way (12-17)
  const siteFirst = siteP.then(e => (e && e.l.length ? { e } : new Promise(() => {})));
  const first = await Promise.race([tlP.then(tl => ({ tl })), siteFirst]);
  if (first.e) return first.e.l.map(t => ({ ...t, src: 'profile-site', site: hostOf(first.e.s) }));
  const tl = first.tl;
  if (tl.cas.length) return tl.cas;
  if (tl.site) {
    const early = await siteP;
    const s = early && hostOf(early.s) === hostOf(tl.site) ? early.l : await byDomainLive(tl.site, true);
    if (s.length) return s.map(t => ({ ...t, src: 'profile-site', site: hostOf(tl.site) }));
  }
  // then the name search (it ran alongside), then the $TICKERs the account posts (the coin's metadata must still name the account)
  const byName = await nameP;
  if (byName.length) return byName;
  const base = termsFor(h, [(await anyProf)?.name || null]);
  const tags = tl.tags.slice(0, 2).filter(t => !base.includes(t));
  return tags.length ? liveSearch('ht:' + h, tags, owns, 'search-x', null, ['x', h]) : [];
}
async function byDomainLive(u, live = true) {
  const h = hostOf(u); if (!h) return [];
  // exact host, then the bare registrable domain (docs.foo.xyz -> foo.xyz)
  const known = domains[h] || domains[regDom(h)] || [];
  if (!live || known.length) return (await pickKnown('site', h, known, live)).map(t => ({ ...t, src: 'token-site' }));
  const label = regDom(h).split('.')[0];
  return (await liveSearch('d:' + regDom(h), termsFor(label), (p) => sitesOf(p).some(s => s === h || regDom(s) === regDom(h)), 'search-site', null, ['site', h])).map(t => ({ ...t, site: h }));
}

// post = { handle, type: TWEET|REPLY|QUOTE|RETWEET, text, urls:[string], mentions:[handle], subHandle, subText, subUrls:[string] }
// onFound gets each source's coins the moment that source answers: a CA written in the post used to wait for the slowest account it named
async function resolvePost(post, { live = true, tm = null, onFound = null } = {}) {
  const tt = async (k, pr) => { const t0 = Date.now(); try { return await pr; } finally { if (tm) tm[k] = (tm[k] || 0) + Date.now() - t0; } };
  const who = String(post.handle).toLowerCase();
  const out = [];
  const add = (how, target, list) => { for (const c of list) out.push({ how, target, ...c }); };
  const how = { REPLY: 'reply', QUOTE: 'quote', RETWEET: 'retweet' }[post.type] || 'mention';
  const urls = (post.urls || []).map(String);
  const targets = new Map();
  if (post.subHandle && post.subHandle.toLowerCase() !== who) targets.set(post.subHandle.toLowerCase(), how);
  for (const m of post.mentions || []) if (m.toLowerCase() !== who && !targets.has(m.toLowerCase())) targets.set(m.toLowerCase(), 'mention');
  for (const u of urls) { const m = /(?:x|twitter)\.com\/([A-Za-z0-9_]{1,15})\/?$/i.exec(u); if (m && !targets.has(m[1].toLowerCase())) targets.set(m[1].toLowerCase(), 'link'); }
  const jobs = [];
  for (const [h, kind] of targets) jobs.push([kind, '@' + h, tt('byHandle', byHandle(h, live))]);
  jobs.push(['ca-in-post', null, tt('casIn', casIn([post.text, ...urls].join(' '))).then(l => l.map(t => ({ ...t, src: 'post-ca' })))]);
  if (post.subText || post.subUrls?.length) jobs.push([how + '-ca', post.subHandle ? '@' + post.subHandle : null, tt('casIn', casIn([post.subText, ...(post.subUrls || [])].join(' '))).then(l => l.map(t => ({ ...t, src: 'sub-ca' })))]);
  for (const u of [...urls, ...(post.subUrls || [])]) jobs.push(['website', hostOf(u), tt('byDomainLive', byDomainLive(u, live)).then(l => l.map(t => ({ ...t, src: t.src === 'search-site' ? 'search-site' : 'post-site', site: hostOf(u) })))]);
  const running = jobs.map(async ([how, target, pr]) => {
    const l = await pr;
    // a coin's site counts only after the accounts the post names: a copy that lists the same site must not pass when its account was refused
    if (onFound && l.length && how === 'website') await Promise.allSettled(running.filter((_, i) => jobs[i][0] !== 'website'));
    if (onFound && l.length) await onFound(l.map(c => ({ how, target, ...c })));
    return l;
  });
  const lists = await Promise.all(running);
  jobs.forEach((j, i) => add(j[0], j[1], lists[i]));
  // one entry per token, strongest reason first
  const seen = new Set();
  return out.filter(c => { const k = c.chain + ':' + norm(c.address); if (seen.has(k)) return false; seen.add(k); return true; });
}

// Does A follow B, right now? X's old v1.1 friendships/show still answers a logged-out guest (the web app's public bearer +
// a guest token, the same pair rettiwt-api uses): no account, free, 187 questions per guest token per 15 min, then a new token.
// Returns { following, followedBy } or null (account gone / X refused).
const XB = 'AAAAAAAAAAAAAAAAAAAAANRILgAAAAAAnNwIzUejRCOuH5E6I8xnZz4puTs%3D1Zv7ttfk8LF81IUq16cHjhLTvJu4FA33AGWWjCpTnA';
let guest = null; const relCache = new Map();
async function guestToken(fresh) {
  if (guest && !fresh && Date.now() - guest.at < 2 * 3600e3) return guest.t;
  const j = await (await fetch('https://api.twitter.com/1.1/guest/activate.json', { method: 'POST', headers: { authorization: 'Bearer ' + XB, 'user-agent': UA }, signal: AbortSignal.timeout(8000) })).json();
  guest = { t: j.guest_token, at: Date.now() }; return guest.t;
}
async function follows(a, b) {
  a = String(a).toLowerCase().replace(/^@/, ''); b = String(b).toLowerCase().replace(/^@/, '');
  const k = a + '>' + b, c = relCache.get(k); if (c && Date.now() - c.at < 3600e3) return c.v;
  for (let i = 0; i < 2; i++) {
    try {
      const r = await fetch(`https://api.x.com/1.1/friendships/show.json?source_screen_name=${a}&target_screen_name=${b}`, { headers: { authorization: 'Bearer ' + XB, 'x-guest-token': await guestToken(i > 0), 'user-agent': UA }, signal: AbortSignal.timeout(8000) });
      if (r.status === 429 || r.status === 401 || r.status === 403) { xStats.relLimited++; continue; }   // token used up: get a new one
      if (!r.ok) { relCache.set(k, { at: Date.now(), v: null }); return null; }
      const s = (await r.json()).relationship?.source || {};
      const v = { following: !!s.following, followedBy: !!s.followed_by }; xStats.relOk++;
      relCache.set(k, { at: Date.now(), v }); return v;
    } catch { xStats.relFail++; }
  }
  return null;
}

// asked for on purpose (outage.cjs): a coin and an account that are always there. No answer, or one without them, = that source is broken
const PROBE_CA = 'DezXAZ8z7PnrnRJjz3wXBoRgixCa6xjnB7YaB1pPB263';
const probes = {
  dex: async () => (await casIn(PROBE_CA)).length === 1 && (await dexSearch('bonk')).length > 0,
  x: async () => { const u = await X.details('solana'); return !!u?.id && (await X.timeline(u.id, 20))?.list?.length > 0; },
};

module.exports = { probes, pumpCoin, xUser, casInBio, guest: X, follows, xStats, resolvePost, byHandle, timelineCas, pinnedOf, casIn, byDomainLive, setProfileFn, pickReal, dexTokens, norm, loadIndex };
