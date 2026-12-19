// Live movers learning (not only our own traders' citations). Every signal we saw (a watched
// account posting / replying / quoting / reposting a CA, or following / mentioning a project's X or site), alerted or not,
// is measured on Axiom's 1m chart once 16 min have passed. Same event rule as movers-study.cjs. Accounts that keep waking up
// existing tokens land in movers-live.json, which run.cjs reads next to movers.json (VIP gate) and rotate.cjs protects.
// Runs every 3 h from the scheduled task "xmajor-movers" (the Claude review task is off since 2026-12-17), in a tab of its own
// on the Axiom Chrome (CDP 9334), one request every 1.2 s.
// A run that hangs on the Chrome (one sat from 12-16 01:23 for a day and blocked every later run) is ended after 45 minutes.
setTimeout(() => { console.error(new Date().toISOString().slice(0, 19), 'impact: 45 min limit, exiting'); process.exit(2); }, 45 * 60e3);   // not unref: a run stuck on a promise the page never answers would otherwise end silently (07:06 run, 12-17)
const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');
const DIR = path.join(__dirname, 'data');
const CACHE = path.join(DIR, 'impact-cache.json');
const log = (...a) => console.log(new Date().toISOString().slice(0, 19), ...a);
const tweetMs = (id) => Number((BigInt(id) >> 22n) + 1288834974657n);

const cache = (() => { try { return JSON.parse(fs.readFileSync(CACHE, 'utf8')); } catch { return {}; } })();
const sigs = fs.readFileSync(path.join(DIR, 'signals.jsonl'), 'utf8').split('\n').filter(Boolean).map(l => { try { return JSON.parse(l); } catch { return null; } }).filter(Boolean);
const todo = [];
const seen = new Set();
for (const s of sigs) {
  if (s.chain !== 'solana' || !s.address || !s.who) continue;
  const P = s.tweetId ? tweetMs(s.tweetId) : s.at;
  const k = s.who + '|' + s.address + '|' + Math.floor(P / 60e3);
  if (seen.has(k) || cache[k] || P > Date.now() - 16 * 60e3) continue;
  seen.add(k); todo.push({ k, s, P });
}
log('signals', sigs.length, 'to measure', todo.length);

const aggregate = () => {
  const acc = {};
  for (const v of Object.values(cache)) {
    if (v.err) continue;
    const a = acc[v.h] ||= { events: 0, measured: 0, tokens: [], hows: {} };
    a.measured++; a.hows[v.how] = (a.hows[v.how] || 0) + 1;
    if (v.event) { a.events++; if (a.tokens.length < 5 && !a.tokens.includes(v.token)) a.tokens.push(v.token); }
  }
  // scanner bots post what is already moving, and untracked accounts are out on the owner's order: never movers
  const no = new Set(['arctokenscan', 'chainphantomhq', 'pumpscout555', 'peepradars', 'bankrbot']);
  for (const f of ['scanners.json', 'untracked.json']) { try { for (const h of JSON.parse(fs.readFileSync(path.join(DIR, f), 'utf8'))) no.add(String(h).toLowerCase()); } catch {} }
  const live = Object.fromEntries(Object.entries(acc).filter(([h, a]) => !no.has(h) && a.events >= 2 || (a.events >= 1 && a.measured <= 3)).sort((x, y) => y[1].events - x[1].events));
  fs.writeFileSync(path.join(DIR, 'movers-live.json'), JSON.stringify(live, null, 1));
  fs.writeFileSync(path.join(DIR, 'impact-all.json'), JSON.stringify(acc));
  return Object.keys(live).length;
};

(async () => {
  if (!todo.length) { log('nothing new; live movers', aggregate()); process.exit(0); }
  const b = await chromium.connectOverCDP('http://127.0.0.1:9334');
  const pg = await b.contexts()[0].newPage(); await require('./tabs.cjs').register(pg, 9334);
  const bye = async (c) => { await pg.close().catch(() => {}); process.exit(c); };
  process.on('SIGINT', () => bye(0)); process.on('SIGTERM', () => bye(0));
  try {
    await pg.goto('https://axiom.trade/pulse', { waitUntil: 'domcontentloaded', timeout: 60000 }); await pg.bringToFront().catch(() => {}); await pg.waitForTimeout(4000);   // Chrome freezes background tabs: their fetches never answer
    let n = 0, fails = 0;
    for (const { k, s, P } of todo) {
      let r;
      try {
        r = await pg.evaluate(async ([tok, P]) => {
          const u = `https://sol-api1.axiom.trade/token-chart?tokenAddress=${tok}&from=${P - 60 * 60e3}&to=${P + 16 * 60e3}&interval=1m&countBars=80&currency=USD&showOutliers=false`;
          const x = await fetch(u, { credentials: 'include', signal: AbortSignal.timeout(15000) });
          if (!x.ok) return { err: x.status };
          return { bars: (await x.json()).bars || [] };
        }, [s.address, P]);
      } catch (e) { r = { err: String(e.message).slice(0, 60) }; }
      if (r.err) { fails++; if (fails <= 3) log('fail', s.address, r.err); if (r.err === 429) { log('429, waiting 60 s'); await new Promise(z => setTimeout(z, 60000)); } continue; } // retried next run
      const bars = r.bars.filter(x => x[0] >= P - 60 * 60e3 && x[0] <= P + 16 * 60e3);
      const pre = bars.filter(x => x[0] < P), post = bars.filter(x => x[0] >= P - 59e3 && x[0] < P + 15 * 60e3);
      const before = pre.length ? pre[pre.length - 1][4] : (post[0] ? post[0][1] : null);
      const volPre = pre.reduce((a, x) => a + (x[5] || 0), 0), volPost = post.reduce((a, x) => a + (x[5] || 0), 0);
      const hi = post.reduce((m, x) => Math.max(m, x[2]), 0);
      const up = before ? hi / before : 0;
      const event = volPost >= 15000 && volPost >= 3 * (volPre / 4) && up >= 1.4;
      cache[k] = { h: s.who, how: s.how, token: s.address, P, volPre: Math.round(volPre), volPost: Math.round(volPost), up: +up.toFixed(2), event, alerted: !!s.alert };
      if (++n % 25 === 0) fs.writeFileSync(CACHE, JSON.stringify(cache));
      await new Promise(z => setTimeout(z, 1200));
    }
    fs.writeFileSync(CACHE, JSON.stringify(cache));
    log('measured', n, 'fails', fails, 'live movers', aggregate());
  } finally { await bye(0); }
})();
