// node xmajor-sidecar/track.cjs <handle> [handle...]  — puts accounts on the Axiom X lists by hand (the opposite of untrack.cjs):
// fills free slots on account 2 (CDP 9335) first, then account 1 (9334). Add them to must-watch.json too so rotation keeps them.
// Uses a tab of its own per Chrome and closes only that tab.
const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');
const DIR = path.join(__dirname, 'data');
let todo = process.argv.slice(2).map(h => h.toLowerCase().replace(/^@/, '')).filter(h => /^\w{1,15}$/.test(h));
if (!todo.length) { console.log('usage: track.cjs <handle> [handle...]'); process.exit(1); }
(async () => {
  for (const port of [9335, 9334]) {
    if (!todo.length) break;
    let pg;
    try {
      const b = await chromium.connectOverCDP('http://127.0.0.1:' + port);
      pg = await b.contexts()[0].newPage();
      await pg.goto('https://axiom.trade/pulse', { waitUntil: 'domcontentloaded', timeout: 60000 });
      await pg.waitForTimeout(4000);
      const api = (method, u, body) => pg.evaluate(async ([method, u, body]) => {
        const r = await fetch('https://api.axiom.trade/social-tracker/' + u, { method, credentials: 'include', headers: body ? { 'content-type': 'application/json' } : {}, body: body ? JSON.stringify(body) : undefined });
        return { s: r.status, j: await r.json().catch(() => null) };
      }, [method, u, body]);
      const subs = ((await api('GET', 'subscriptions?v=2')).j?.subscriptions || []).map(s => s.handle.toLowerCase());
      const ent = (await api('GET', 'entitlement?v=2')).j || {};
      const cap = Number(ent.maxSubscriptions ?? ent.limit ?? ent.max ?? ent.maxHandles ?? 0) || (port === 9335 ? 1000 : 500);
      let free = cap - subs.length;
      console.log(port, 'subs', subs.length, 'cap', cap, 'free', free);
      const file = path.join(DIR, port === 9334 ? 'axiom-subs.json' : 'axiom-subs-' + port + '.json');
      const list = new Set(subs);
      for (const h of [...todo]) {
        if (list.has(h)) { todo = todo.filter(x => x !== h); console.log(port, h, 'already there'); continue; }
        if (free <= 0) break;
        const r = await api('POST', 'add', { platform: 'twitter', handle: h, v: 2 });
        console.log(port, 'add', h, r.s, r.s === 200 ? '' : (r.j?.message || r.j?.error || ''));
        if (r.s === 200) { list.add(h); free--; todo = todo.filter(x => x !== h); }
        await pg.waitForTimeout(300);
      }
      fs.writeFileSync(file, JSON.stringify([...list]));
    } catch (e) { console.log(port, e.message); } finally { await pg?.close().catch(() => {}); }
  }
  if (todo.length) console.log('NOT ADDED (no free slot):', todo.join(' '));
  process.exit(0);
})();
