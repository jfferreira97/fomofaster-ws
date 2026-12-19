// node experiments/vipwatch/untrack.cjs <handle>  — same as the "🗑 Untrack" button under an alert: off both Axiom lists,
// never re-added by rotation (rotation-skip.json), never alerted again (untracked.json). Uses a tab of its own per Chrome.
const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');
const DIR = path.join(__dirname, 'data');
const h = String(process.argv[2] || '').toLowerCase().replace(/^@/, '');
if (!/^\w{1,15}$/.test(h)) { console.log('usage: untrack.cjs <handle>'); process.exit(1); }
(async () => {
  for (const port of [9334, 9335]) {
    let pg;
    try {
      const b = await chromium.connectOverCDP('http://127.0.0.1:' + port);
      pg = await b.contexts()[0].newPage(); await require('./tabs.cjs').register(pg, port);
      await pg.goto('https://axiom.trade/pulse', { waitUntil: 'domcontentloaded', timeout: 60000 });
      const s = await pg.evaluate(async (h) => { const r = await fetch('https://api.axiom.trade/social-tracker/remove', { method: 'POST', credentials: 'include', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ platform: 'twitter', handle: h }) }); return r.status; }, h);
      console.log(port, 'remove', s);
    } catch (e) { console.log(port, e.message); } finally { await pg?.close().catch(() => {}); }
  }
  for (const fn of fs.readdirSync(DIR).filter(x => /^axiom-subs(-\d+)?\.json$/.test(x))) {
    const l = JSON.parse(fs.readFileSync(path.join(DIR, fn), 'utf8')); if (l.includes(h)) { fs.writeFileSync(path.join(DIR, fn), JSON.stringify(l.filter(x => x !== h))); console.log('dropped from', fn); }
  }
  for (const fn of ['untracked.json', 'rotation-skip.json']) {
    let l = []; try { l = JSON.parse(fs.readFileSync(path.join(DIR, fn), 'utf8')); } catch {}
    if (!l.includes(h)) { l.push(h); fs.writeFileSync(path.join(DIR, fn), JSON.stringify(l)); }
  }
  process.exit(0);
})();
