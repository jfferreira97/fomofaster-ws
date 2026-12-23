// The accounts that never leave the Axiom lists and always pass the major-account bar: data/max-bid.json (lowercase handles, no @).
// The last good copy is kept in max-bid.last.json and used while the file is missing, broken or empty. Never returns an empty list: null = no copy at all.
const fs = require('fs');
const path = require('path');
const DIR = path.join(__dirname, 'data');
const read = (f) => {
  try {
    const l = JSON.parse(fs.readFileSync(f, 'utf8'));
    if (!Array.isArray(l)) return null;
    const out = [...new Set(l.filter(h => typeof h === 'string' && h).map(h => h.toLowerCase().replace(/^@/, '')))];
    return out.length ? out : null;
  } catch { return null; }
};
function loader(dir = DIR, log = console.error) {
  const file = path.join(dir, 'max-bid.json'), last = path.join(dir, 'max-bid.last.json');
  let good = null, stamp = null, warned = false;
  return () => {
    let now = null; try { const s = fs.statSync(file); now = s.mtimeMs + ':' + s.size; } catch {}
    if (good && now && now === stamp) return good;
    const l = now && read(file);
    if (l) {
      good = l; stamp = now; warned = false;
      if (JSON.stringify(read(last)) !== JSON.stringify(l)) {
        try { const tmp = last + '.' + process.pid + '.tmp'; fs.writeFileSync(tmp, JSON.stringify(l)); fs.renameSync(tmp, last); } catch {}
      }
      return good;
    }
    stamp = null;
    if (!good) good = read(last);
    if (!warned) { warned = true; log('max-bid.json is missing or broken: ' + (good ? 'using the last good list (' + good.length + ')' : 'and there is no earlier copy')); }
    return good;
  };
}
module.exports = { loader, fixedAccounts: loader() };
