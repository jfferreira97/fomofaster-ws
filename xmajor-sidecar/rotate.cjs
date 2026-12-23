// Weekly rotation of the Axiom X list (fixed slot count): drop accounts that give us nothing, add the ones
// our traders keep citing. Usage: node rotate.cjs [--apply] [--max 25]
//  protected: proven in our data (vip-watchlist tokens>=3), a signal in the last 14 days, cited by >=2 traders
//             in the last 30 days, or added less than 7 days ago.
//  candidates: cited by >=2 distinct traders in the last 30 days (traders' own accounts excluded), then Axiom top-handles.
const { axiomPage } = require('./axiom-cdp.cjs');   // raw CDP: Playwright's connectOverCDP hangs on the Axiom Chromes
const { DatabaseSync } = require('node:sqlite');
const fs = require('fs');
const path = require('path');

const DIR = path.join(__dirname, 'data');
const APPLY = process.argv.includes('--apply');
const MAX = Number((process.argv[process.argv.indexOf('--max') + 1]) || 25) || 25;
const DAY = 86400e3, now = Date.now();
const readJsonl = (f) => { try { return fs.readFileSync(path.join(DIR, f), 'utf8').trim().split('\n').filter(Boolean).map(JSON.parse); } catch { return []; } };
// the owner's own picks (on the list before this script existed) never rotate out
// --cdp <port>: which Axiom account (9334 = account 1, 9335 = account 2 with 1000 slots)
const PORT = Number(process.argv.includes('--cdp') ? process.argv[process.argv.indexOf('--cdp') + 1] : 9334);
const SUF = PORT === 9334 ? '' : '-' + PORT;
// --fill: no drops, fill every free slot from the wider pool (all accounts our traders cited, backtest misses)
const FILL = process.argv.includes('--fill');
// --nograce: the 7-day grace of recently added accounts does not protect them (to make room for must-watch accounts, 2026-12-18)
const NOGRACE = process.argv.includes('--nograce');
// account 2: the owner's 16 picks came before the bulk fill of 2026-12-15 00:30 (that fill is Claude's, not his)
const OWNER_BEFORE = Date.parse(PORT === 9334 ? '2026-12-14T14:00:00Z' : '2026-12-15T00:30:00Z');
// the first bulk import (14:00-18:00 UTC on 2026-12-14) gets no 7-day grace; accounts rotated in later do
const BULK_END = Date.parse('2026-12-14T18:00:00Z');
const SKIP_F = path.join(DIR, 'rotation-skip.json');
const skip = new Set(fs.existsSync(SKIP_F) ? JSON.parse(fs.readFileSync(SKIP_F, 'utf8')) : ['grok']);
// accounts the owner untracked by hand (Telegram button / untrack.cjs): never added again, not even as must-watch or mover
try { for (const h of JSON.parse(fs.readFileSync(path.join(DIR, 'untracked.json'), 'utf8'))) skip.add(h); } catch {}
const LINK = /(?:x|twitter)\.com\/([A-Za-z0-9_]{1,15})\/status\/(\d{10,22})/g;

// citations by our traders, last 30 days
const db = new DatabaseSync(path.join(__dirname, '..', 'telegram-bot', 'TelegramBot', 'fomofaster_ws.db'), { readOnly: true });
const own = new Set(), cite = {};
const since = new Date(now - 31 * DAY).toISOString().replace('T', ' ').slice(0, 19);
for (const r of db.prepare("select lower(json_extract(RawJson,'$.author.xUsername')) x, lower(ActorHandle) a, json_extract(RawJson,'$.createdAt') c, RawJson j, CoinMint t from PumpEvents where Kind='callout' and CreatedAt > ?").iterate(since)) {
  if (r.x) own.add(r.x); if (r.a) own.add(r.a);
  for (const m of r.j.matchAll(LINK)) { const o = (cite[m[1].toLowerCase()] ||= { tr: new Set(), tok: new Set(), last: 0 }); o.tr.add(r.a); o.tok.add(r.t); o.last = Math.max(o.last, Date.parse(r.c)); }
}
for (const r of db.prepare("select lower(UserHandle) a, json_extract(RawJson,'$.createdAt') c, json_extract(RawJson,'$.comment.comment') j, TokenAddress t from WsEvents where Type='thesis' and CreatedAt > ?").iterate(since)) {
  if (r.a) own.add(r.a);
  for (const m of String(r.j).matchAll(LINK)) { const o = (cite[m[1].toLowerCase()] ||= { tr: new Set(), tok: new Set(), last: 0 }); o.tr.add(r.a); o.tok.add(r.t); o.last = Math.max(o.last, Date.parse(r.c)); }
}
for (const h of ['i', 'x', 'home', 'search']) delete cite[h];

const proven = new Set(JSON.parse(fs.readFileSync(path.join(DIR, 'vip-watchlist.json'), 'utf8')).filter(a => (a.tokens || a.ourTokens || 0) >= 3).map(a => a.handle.toLowerCase()));
const sigBy = {}; for (const s of readJsonl('signals.jsonl')) if (now - s.at < 14 * DAY) sigBy[s.who] = (sigBy[s.who] || 0) + 1;
const actBy = {}; for (const t of readJsonl('tweets.jsonl')) if (now - t.arrivedMs < 14 * DAY) actBy[t.handle] = (actBy[t.handle] || 0) + 1;

(async () => {
  const p = await axiomPage(PORT);
  try {
    const api = (method, u, body) => p.evaluate(async ([method, u, body]) => {
      const r = await fetch('https://api.axiom.trade/social-tracker/' + u, { method, credentials: 'include', headers: body ? { 'content-type': 'application/json' } : {}, body: body ? JSON.stringify(body) : undefined });
      return { s: r.status, j: await r.json().catch(() => null) };
    }, [method, u, body]);
    const subs = (await api('GET', 'subscriptions?v=2')).j.subscriptions;
    const ent = (await api('GET', 'entitlement?v=2')).j;
    const top = ((await api('GET', 'top-handles?v=2')).j?.handles || []).map(h => h.handle.toLowerCase());
    const watched = new Set(subs.map(s => s.handle.toLowerCase()));
    // accounts already on the OTHER Axiom account's list are covered: never add them twice
    for (const f of fs.readdirSync(DIR).filter(f => /^axiom-subs(-\d+)?\.json$/.test(f) && f !== 'axiom-subs' + SUF + '.json')) { try { for (const h of JSON.parse(fs.readFileSync(path.join(DIR, f), 'utf8'))) watched.add(h); } catch {} }

    // scanner / launcher bots (detected by run.cjs: mostly-CA posts, many a day) post what already moves: first out, never back
    // must-watch.json: top-tier ecosystem accounts (chain / launchpad / founders): always on the list, first in, never out
    let must = []; try { must = JSON.parse(fs.readFileSync(path.join(DIR, 'must-watch.json'), 'utf8')).map(h => h.toLowerCase()); } catch {}
    // max-bid.json: accounts that keep their place on the list, nothing else: whether they alert is still up to run.cjs
    try { must = [...new Set([...must, ...JSON.parse(fs.readFileSync(path.join(DIR, 'max-bid.json'), 'utf8')).map(h => h.toLowerCase())])]; } catch {}
    // proven market movers (movers-study.cjs on traders' citations, impact.cjs on everything run.cjs saw): kept and added like must-watch
    const movers = []; for (const f of ['movers.json', 'movers-live.json']) { try { movers.push(...Object.keys(JSON.parse(fs.readFileSync(path.join(DIR, f), 'utf8')))); } catch {} }
    let bots = []; try { bots = JSON.parse(fs.readFileSync(path.join(DIR, 'scanners.json'), 'utf8')); } catch {}
    for (const h of bots) skip.add(h);
    // 500k+ followers alert on their own (run.cjs vipWhy "mega account"): never dropped for a smaller one
    let fol = {}; try { fol = JSON.parse(fs.readFileSync(path.join(DIR, 'followers.json'), 'utf8')); } catch {}
    const scored = subs.map(s => {
      const h = s.handle.toLowerCase(), c = cite[h];
      if (bots.includes(h) && Date.parse(s.createdAt) >= OWNER_BEFORE) return { h, prot: false, score: -100 };
      const prot = must.includes(h) || (fol[h] || 0) >= 500000 || movers.includes(h) || Date.parse(s.createdAt) < OWNER_BEFORE || proven.has(h) || sigBy[h] > 0 || (c && c.tr.size >= 2) || (!NOGRACE && Date.parse(s.createdAt) > BULK_END && now - Date.parse(s.createdAt) < 7 * DAY);
      return { h, prot, score: (sigBy[h] || 0) * 10 + (c ? c.tr.size * 3 + c.tok.size : 0) + Math.min(actBy[h] || 0, 20) / 10 + Math.log10((s.supportCount || 1) + 1) };
    });
    const droppable = scored.filter(s => !s.prot).sort((a, b) => a.score - b.score);
    // hot first: an account whose post our traders cited in the last 72h posts another mover within 7 days 35% of the
    // time (measured 2026-12-14), so it gets a slot the same day; then the 30-day regulars (>=2 traders)
    const hot = (o) => now - o.last < 3 * DAY;
    const cands = Object.entries(cite).filter(([h, o]) => !watched.has(h) && !own.has(h) && !skip.has(h) && (o.tr.size >= 2 || hot(o)))
      .sort((a, b) => hot(b[1]) - hot(a[1]) || b[1].tr.size - a[1].tr.size || b[1].tok.size - a[1].tok.size || b[1].last - a[1].last)
      .map(([h, o]) => ({ h, why: (hot(o) ? 'hot, ' : '') + o.tr.size + ' traders / ' + o.tok.size + ' tokens' }));
    for (const h of movers) if (!watched.has(h) && !skip.has(h) && !cands.some(c => c.h === h)) cands.unshift({ h, why: 'market mover' });
    for (const h of must.slice().reverse()) if (!watched.has(h) && !skip.has(h) && !cands.some(c => c.h === h)) cands.unshift({ h, why: 'must-watch' });
    for (const h of top) if (!watched.has(h) && !skip.has(h) && !cands.some(c => c.h === h)) cands.push({ h, why: 'axiom top-tracked' });

    if (FILL) {
      const seen = new Set(cands.map(c => c.h));
      const push = (h, why) => { h = String(h || '').toLowerCase(); if (!/^\w{1,15}$/.test(h) || ['i', 'x', 'home', 'search', 'intent'].includes(h)) return; if (watched.has(h) || own.has(h) || skip.has(h) || seen.has(h)) return; seen.add(h); cands.push({ h, why }); };
      const rd = (f) => { try { return JSON.parse(fs.readFileSync(path.join(DIR, f), 'utf8')); } catch { return []; } };
      for (const a of rd('bt-not-watched.json').filter(a => a.traders >= 2).sort((a, b) => b.traders - a.traders || b.tokens - a.tokens)) push(a.handle, 'backtest: ' + a.traders + ' traders');
      for (const a of rd('vip-watchlist.json')) push(a.handle, 'vip-watchlist');
      for (const a of rd('add-candidates.json')) push(a.handle, 'candidate');
      for (const [h, o] of Object.entries(cite).sort((a, b) => b[1].tr.size - a[1].tr.size || b[1].last - a[1].last)) push(h, 'cited by ' + o.tr.size);
      for (const a of rd('bt-not-watched.json').sort((a, b) => b.traders - a.traders || b.tokens - a.tokens)) push(a.handle, 'backtest');
    }
    const free = Math.max(0, ent.supportsTotal - subs.length);
    const nAdd = Math.min(cands.length, FILL ? free : free + Math.min(MAX, droppable.length));
    const drop = droppable.slice(0, Math.max(0, nAdd - free));
    const add = cands.slice(0, nAdd);
    const plan = { at: new Date().toISOString(), port: PORT, fill: FILL, apply: APPLY, slots: ent.supportsTotal, used: subs.length, protectedCount: scored.filter(s => s.prot).length,
      drop: drop.map(d => d.h), add: add.map(a => a.h + ' (' + a.why + ')') };
    console.log(JSON.stringify(plan, null, 1));
    if (APPLY) {
      for (const d of drop) { const r = await api('POST', 'remove', { platform: 'twitter', handle: d.h }); if (r.s !== 200) console.log('remove failed', d.h, r.s); await p.waitForTimeout(250); }
      for (const a of add) { const r = await api('POST', 'add', { platform: 'twitter', handle: a.h, v: 2 }); if (r.s !== 200) { console.log('add failed', a.h, r.s, r.j?.message || r.j?.error); skip.add(a.h); } await p.waitForTimeout(250); }
      fs.writeFileSync(SKIP_F, JSON.stringify([...skip]));
      const after = (await api('GET', 'subscriptions?v=2')).j.subscriptions.map(s => s.handle.toLowerCase());
      fs.writeFileSync(path.join(DIR, 'axiom-subs' + SUF + '.json'), JSON.stringify(after));
      const full = (await api('GET', 'subscriptions?v=2')).j.subscriptions;
      // one support map for both accounts (run.cjs reads it for relevance): merge
      let sup = {}; try { sup = JSON.parse(fs.readFileSync(path.join(DIR, 'axiom-support.json'), 'utf8')); } catch {}
      for (const x of full) sup[x.handle.toLowerCase()] = x.supportCount;
      fs.writeFileSync(path.join(DIR, 'axiom-support.json'), JSON.stringify(sup));
      plan.after = after.length;
    }
    fs.appendFileSync(path.join(DIR, 'rotation.jsonl'), JSON.stringify(plan) + '\n');
  } finally { await p.close(); process.exit(0); }
})();
