// What the daily review of the X accounts looks at, no AI here: for every account that can alert, two weeks of its
// touches and how those coins did, the contracts it posted itself, how old they were and which wallet made them. pick() keeps the few that
// look like a deployer, a pusher of new coins, one that stopped working, or one that got better.
const fs = require('fs');
const path = require('path');
const DAY = 86400e3, NEW_MIN = 180;
const CA = /(?<![1-9A-HJ-NP-Za-km-z])[1-9A-HJ-NP-Za-km-z]{32,44}(?![1-9A-HJ-NP-Za-km-z])/g;
const isCa = (c) => /\d/.test(c) && /[a-z]/.test(c) && /[A-Z]/.test(c);

// only the end of a big log: the first line kept may be cut, JSON.parse drops it
function tail(file, bytes) {
  const fd = fs.openSync(file, 'r');
  try { const size = fs.fstatSync(fd).size, n = Math.min(size, bytes), b = Buffer.alloc(n); fs.readSync(fd, b, 0, n, size - n); return b.toString('utf8').split('\n'); } finally { fs.closeSync(fd); }
}

function facts({ dir, accounts, now = Date.now(), days = 14 }) {
  const by = new Map(accounts.filter(a => !a.removed && a.alerts).map(a => [a.handle, { ...a, coins: new Map(), own: new Map(), alertsSent: 0, posts: [] }]));
  const since = now - days * DAY;
  // touches: the first one of each coin, with the market cap after it (5 min to 12 h)
  for (const s of JSON.parse(fs.readFileSync(path.join(dir, 'signals-state.json'), 'utf8'))) {
    const a = by.get(s.who); if (!a || s.at < since || s.at > now) continue;
    if (s.alert) a.alertsSent++;
    if (a.coins.has(s.address) || !(s.start?.mc > 0)) continue;
    const mcs = (s.checks || []).map(c => c.mc).filter(x => x > 0);
    a.coins.set(s.address, { symbol: s.symbol, at: s.at, ageMin: s.start.ageMin ?? null, alert: !!s.alert, top: mcs.length ? Math.max(...mcs, s.peakMc || 0) / s.start.mc : null, end: mcs.length >= 3 ? mcs[mcs.length - 1] / s.start.mc : null });
  }
  // the contracts it wrote in its own posts (not reposts, not what it quotes)
  for (const l of tail(path.join(dir, 'tweets.jsonl'), 160e6)) {
    let t; try { t = JSON.parse(l); } catch { continue; }
    const a = by.get(String(t.handle).toLowerCase()), at = t.ms || t.arrivedMs; if (!a || !(at >= since && at <= now) || t.type === 'RETWEET') continue;
    const text = [t.text, ...(t.urls || []).map(u => u.url || '')].join(' ');
    for (const c of new Set(text.match(CA) || [])) if (isCa(c) && !a.own.has(c)) a.own.set(c, at);
    if (t.text) { a.posts.push({ at, type: t.type, text: t.text.replace(/\s+/g, ' ').slice(0, 200) }); if (a.posts.length > 12) a.posts.shift(); }
  }
  return [...by.values()].filter(a => a.coins.size || a.own.size);
}

// makers: contract -> { by: wallet, at: created, ath } or null (unknown)
function sum(a, makers) {
  const own = [...a.own].map(([c, at]) => ({ at, m: makers[c] })).filter(x => x.m?.by), wallets = {};
  for (const x of own) (wallets[x.m.by] ||= []).push(x);
  const top = Object.entries(wallets).sort((p, q) => q[1].length - p[1].length)[0], mins = (l) => l.map(x => (x.at - x.m.at) / 60e3).sort((p, q) => p - q);
  const mid = (l) => (l.length ? l[Math.floor(l.length / 2)] : null), coins = [...a.coins.values()], done = coins.filter(c => c.top != null && c.end != null);
  const split = (l) => ({ coins: l.length, reached2x: l.filter(c => c.top >= 2).length, lost70: l.filter(c => c.end <= 0.3).length });
  const young = (c) => c.ageMin != null && c.ageMin < NEW_MIN;
  return {
    handle: a.handle, followers: a.followers, fixed: !!a.fixed, booleanOn: !!a.noNew, alertsSent: a.alertsSent, bio: null,
    touched: coins.length, touchedNew: coins.filter(young).length, newCoins: split(done.filter(young)), olderCoins: split(done.filter(c => !young(c))),
    ownContracts: a.own.size, ownKnown: own.length, wallet: top ? top[0] : null, sameWallet: top ? top[1].length : 0, wallets: Object.keys(wallets).length,
    sameWalletMedianMin: top ? Math.round(mid(mins(top[1])) * 10) / 10 : null, sameWalletBestCap: top ? Math.max(...top[1].map(x => x.m.ath || 0)) : null,
    ownUnder3h: own.filter(x => (x.at - x.m.at) / 60e3 < NEW_MIN).length, posts: a.posts.slice(-8).map(p => p.type + ': ' + p.text),
  };
}

// a deployer beyond doubt: most contracts it posts were made by one wallet, minutes before, or its bio gives the wallet that made them
const deployer = (f) => (f.sameWallet >= 5 && f.sameWallet / f.ownKnown >= 0.7 && f.sameWalletMedianMin < 60)
  || !!(f.sameWallet >= 3 && f.wallet && (f.bio || '').includes(f.wallet));

// how likely it is to see this few hits by luck alone, when each coin does as well as everyone's
function luck(n, hits, p) { let term = (1 - p) ** n, all = term; for (let k = 1; k <= hits; k++) { term *= (n - k + 1) / k * p / (1 - p); all += term; } return all; }

function why(f, base) {
  if (deployer(f)) return 'deployer';
  if (f.sameWallet >= 3 && f.sameWallet / f.ownKnown >= 0.4 && f.sameWalletMedianMin < 60) return 'maybe deployer';
  if (!f.booleanOn && (f.touchedNew >= 5 && f.touchedNew / f.touched >= 0.4 || f.ownUnder3h >= 4 && f.ownUnder3h / f.ownKnown >= 0.5)) return 'pushes new coins';
  const o = f.olderCoins, p = base.olderCoins.reached2x / Math.max(1, base.olderCoins.coins);
  if (o.coins >= 15 && p > 0 && luck(o.coins, o.reached2x, p) < 0.1) return 'stopped working';
  if (f.booleanOn && f.olderCoins.coins >= 6 && f.touchedNew / Math.max(1, f.touched) < 0.2 && f.olderCoins.reached2x / f.olderCoins.coins >= 0.3) return 'got better';
  return null;
}
module.exports = { facts, sum, why, deployer };
