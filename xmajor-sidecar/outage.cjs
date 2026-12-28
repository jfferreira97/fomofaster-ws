// Tells the owner when finding the coin of a post starts failing, and again when it works: one message per breakdown, never one per error.
// Every question to DexScreener and to X, and every lookup of a big account's post, says here how it ended. A minute is bad when a third of
// them failed, or when the known coin / account asked for on purpose (the probe) did not come back. Three bad minutes in a row = broken;
// five minutes without a bad one = back. A single error, or a one-minute block, says nothing.
const fs = require('fs');
const NAMES = {
  dex: ['DexScreener is not answering', 'alerts are missing until it does', 'DexScreener answers'],
  x: ['X is not answering our reads', 'a coin that is only in a bio, a pinned post or a profile link is missed until it does', 'X answers'],
  look: ['the lookup itself is failing (errors, or stuck without an answer)', 'alerts are missing until it is fixed', 'the lookup works'],
};
const BAD_MIN = 3, GOOD_MIN = 5, MIN = 60e3, STUCK_MS = 3 * MIN;

function create({ send, file = null, log = () => {}, now = Date.now, names = NAMES } = {}) {
  const st = {}; for (const k in names) st[k] = { mins: new Map(), last: null };
  // a restart in the middle of a breakdown still owes the owner the second message
  let open = []; if (file) try { open = JSON.parse(fs.readFileSync(file, 'utf8')); } catch {}
  const save = () => { if (file) try { fs.writeFileSync(file, JSON.stringify(open)); } catch (e) { log('outage file', e.message); } };
  const slot = (k) => { const m = Math.floor(now() / MIN), l = st[k].mins; if (!l.has(m)) { l.set(m, { ok: 0, fail: 0, probe: false }); for (const x of l.keys()) if (x < m - 60) l.delete(x); } return l.get(m); };
  const ok = (k) => { slot(k).ok++; };
  const fail = (k, e, probe = false) => { const s = slot(k), seen = s.fail++; if (probe) s.probe = true; if (!(probe && seen)) st[k].last = String(e?.message || e || 'no answer').split('\n')[0].slice(0, 120); };
  const bad = (b) => b.probe || (b.fail > 0 && b.fail * 3 >= b.ok + b.fail);
  // the minutes that are over and had questions, newest first
  const past = (k) => { const m = Math.floor(now() / MIN); return [...st[k].mins].filter(([x]) => x < m).sort((a, b) => b[0] - a[0]); };
  const badRun = (k) => { const l = past(k), i = l.findIndex(([, b]) => !bad(b)); return i < 0 ? l : l.slice(0, i); };
  const good = (k) => { const l = past(k).slice(0, GOOD_MIN); return l.length === GOOD_MIN && l.every(([, b]) => !bad(b)); };
  // something failed lately: the probe then asks every minute, so there is an answer to judge also when no posts come
  const doubt = () => open.length > 0 || Object.keys(st).some(k => past(k).slice(0, 2).some(([, b]) => bad(b)) || [...st[k].mins.values()].pop()?.fail > 0);
  const watch = async (k, p) => {
    let late; const t = setTimeout(() => { late = true; fail(k, 'no answer after ' + STUCK_MS / MIN + ' min'); }, STUCK_MS); t.unref?.();
    try { const v = await p; if (!late) ok(k); return v; } catch (e) { if (!late) fail(k, e); throw e; } finally { clearTimeout(t); }
  };
  const mins = (ms) => { const m = Math.max(1, Math.round(ms / MIN)); return m < 120 ? m + ' min' : (m / 60).toFixed(1) + ' h'; };
  const cap = (s) => s[0].toUpperCase() + s.slice(1);
  let busy = false;
  async function tick() {
    if (busy) return; busy = true;
    try {
      const inOpen = new Set(open.flatMap(o => o.kinds));
      const broken = Object.keys(st).filter(k => !inOpen.has(k) && badRun(k).length >= BAD_MIN);
      if (broken.length) {
        // the network going down breaks them all, a minute apart: the one that looks broken too is waited for, so it is one message
        const from = Math.min(...broken.map(k => badRun(k).at(-1)[0])) * MIN;
        const almost = Object.keys(st).some(k => !inOpen.has(k) && !broken.includes(k) && badRun(k).length > 0);
        if (!almost || now() - from > (BAD_MIN + 3) * MIN) { open.push({ kinds: broken, from, told: false }); save(); log('OUTAGE', broken.join(' '), broken.map(k => st[k].last).join(' | ')); }
      }
      for (const o of [...open]) {
        const back = o.kinds.every(k => !names[k] || good(k));
        if (!back && !o.told) {
          const n = o.kinds.map(k => names[k]);
          o.told = await send('⚠️ X Major Interaction: trouble finding the coin of a post.\n' + n.map((x, i) => `${cap(x[0])}: ${x[1]}. Last error: ${st[o.kinds[i]].last}.`).join('\n') + `\nIt started ${mins(now() - o.from)} ago. You get one more message when it is back.`).catch(() => false);
          if (o.told) save();
        } else if (back) {
          const n = o.kinds.map(k => names[k]?.[2]).filter(Boolean).join(', ');
          // not told: the message about the breakdown never left (no network), so this one says both
          if (await send(`✅ X Major Interaction: finding coins is back to normal${n ? ' (' + n + ')' : ''}. It was failing for ${mins(now() - GOOD_MIN * MIN - o.from)}.`).catch(() => false)) { open.splice(open.indexOf(o), 1); save(); log('OUTAGE over', o.kinds.join(' ')); }
        }
      }
    } finally { busy = false; }
  }
  return { ok, fail, watch, tick, doubt, state: () => ({ open, bad: Object.fromEntries(Object.keys(st).map(k => [k, badRun(k).length])) }) };
}

// The one the whole program shares. run.cjs calls start(); anything else that uses resolve.cjs only counts, and tells nobody.
let main = create({ send: async () => false });
const EVERY = 5 * MIN;   // the probe, when nothing is wrong
function start({ send, file, log, probes }) {
  main = create({ send, file, log });
  let at = 0;
  const probe = async () => {
    if (Date.now() - at < (main.doubt() ? MIN : EVERY) - 2000) return; at = Date.now();
    await Promise.all(Object.entries(probes).map(async ([k, f]) => { try { if (!(await f())) throw new Error('it answers, but without what it should'); main.ok(k); } catch (e) { main.fail(k, e, true); } }));
  };
  const run = () => { probe().catch(e => log('outage probe', e.message)); main.tick().catch(e => log('outage', e.message)); };
  run(); return setInterval(run, 20e3);
}
module.exports = { create, start, STUCK_MS, ok: (k) => main.ok(k), fail: (k, e) => main.fail(k, e), watch: (k, p) => main.watch(k, p), state: () => main.state() };
