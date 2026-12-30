// The Trackers tab of the dashboard: every X account on our lists, when and why it was added, whether its touches can become alerts,
// how many of them were on new coins, and the two things the admin can change: "no alerts for new coins" (minAgeMin in
// vip-rules.json) and take it off for good (untracked.json, see untrack in run.cjs). Reads the files the sidecar already keeps.
const fs = require('fs');
const path = require('path');
const NEW_MIN = 180;   // a coin under 3 h old is new
const VALID = /^\w{1,15}$/;

module.exports = ({ dir, vipWhy, fixed, followers }) => {
  const f = (n) => path.join(dir, n);
  const read = (n, d) => { try { return JSON.parse(fs.readFileSync(f(n), 'utf8')); } catch { return d; } };
  const write = (n, v) => { const t = f(n) + '.tmp'; fs.writeFileSync(t, v); fs.renameSync(t, f(n)); };
  const rows = (n) => { try { return fs.readFileSync(f(n), 'utf8').split('\n').flatMap(l => { try { return l ? [JSON.parse(l)] : []; } catch { return []; } }); } catch { return []; } };

  // touches per account from signals.jsonl, read once and then only what was added
  let pos = 0, rest = Buffer.alloc(0), per = new Map();
  function touches() {
    let size = 0; try { size = fs.statSync(f('signals.jsonl')).size; } catch { return per; }
    if (size < pos) { pos = 0; rest = Buffer.alloc(0); per = new Map(); }
    if (size === pos) return per;
    const b = Buffer.alloc(size - pos), fd = fs.openSync(f('signals.jsonl'), 'r'); let n = 0;
    try { n = fs.readSync(fd, b, 0, b.length, pos); } finally { fs.closeSync(fd); }
    pos += n;
    const all = Buffer.concat([rest, b.subarray(0, n)]), cut = all.lastIndexOf(10); rest = all.subarray(cut + 1);
    for (const l of all.subarray(0, cut + 1).toString('utf8').split('\n')) {
      let s; try { s = JSON.parse(l); } catch { continue; }
      if (!s?.who || !s.address) continue;
      let o = per.get(s.who); if (!o) per.set(s.who, o = { coins: new Set(), fresh: new Set(), sent: 0, last: 0 });
      o.coins.add(s.address); if (s.start?.ageMin != null && s.start.ageMin < NEW_MIN) o.fresh.add(s.address);
      if (s.alert) o.sent++; if (s.at > o.last) o.last = s.at;
    }
    return per;
  }

  // the last time each account went onto a list by itself, and why ("hot, 3 traders / 2 tokens", "market mover")
  function added() {
    const m = new Map();
    for (const p of rows('rotation.jsonl')) if (p.apply) for (const a of p.add || []) {
      const x = /^(\w{1,15})(?: \((.*)\))?$/.exec(a); if (x) m.set(x[1].toLowerCase(), { at: p.at, why: x[2] || null });
    }
    return m;
  }

  function list() {
    const on = new Set(), gone = new Set(read('untracked.json', []).map(h => String(h).toLowerCase()));
    for (const n of fs.readdirSync(dir).filter(x => /^axiom-subs(-\d+)?\.json$/.test(x))) for (const h of read(n, [])) on.add(String(h).toLowerCase());
    for (const h of read('j7-accounts.json', {}).accounts || []) on.add(String(h).toLowerCase());
    const must = new Set(fixed() || []), rules = read('vip-rules.json', {}), t = touches(), add = added(), fol = followers();
    const movers = { ...read('movers-live.json', {}), ...read('movers.json', {}) };
    const when = new Map(rows('untracked.jsonl').filter(x => x.handle).map(x => [String(x.handle).toLowerCase(), x.at]));
    const one = (h, removed) => {
      const a = add.get(h), s = t.get(h);
      return { handle: h, removed, removedAt: removed ? when.get(h) || null : null, addedAt: a?.at || null, addedWhy: a?.why || null, fixed: must.has(h), followers: fol[h] ?? null,
        alerts: removed ? null : must.has(h) ? 'fixed account' : vipWhy(h, fol[h] || 0, movers), noNew: rules[h]?.minAgeMin >= NEW_MIN,
        coins: s?.coins.size || 0, fresh: s?.fresh.size || 0, sent: s?.sent || 0, lastAt: s?.last ? new Date(s.last).toISOString() : null };
    };
    return [...[...on].filter(h => VALID.test(h) && !gone.has(h)).map(h => one(h, false)), ...[...gone].filter(h => VALID.test(h)).map(h => one(h, true))];
  }

  function setNoNew(h, on) {
    let rules; try { rules = JSON.parse(fs.readFileSync(f('vip-rules.json'), 'utf8')); } catch (e) { if (e.code !== 'ENOENT') throw e; rules = {}; }   // a broken file is not written over
    const r = { ...rules[h] };
    if (on) { r.minAgeMin = NEW_MIN; r.why ||= 'admin, dashboard: no alerts for new coins'; } else delete r.minAgeMin;
    if (r.minAgeMin || (r.ignoreSymbols || []).length) rules[h] = r; else delete rules[h];
    write('vip-rules.json', JSON.stringify(rules, null, 1));
  }

  // undo a removal: the lists may take the account again by themselves; it is not put back now
  function allow(h) {
    for (const n of ['untracked.json', 'rotation-skip.json']) { const l = read(n, null); if (Array.isArray(l) && l.includes(h)) write(n, JSON.stringify(l.filter(x => x !== h))); }
  }
  return { list, setNoNew, allow };
};
