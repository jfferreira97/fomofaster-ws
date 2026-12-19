// Tabs that a short-lived script opens in an Axiom Chrome. A script that is killed (a timeout, a restart) never closes its tab, and
// on 2026-12-19 the owner found dozens of them open. Each such tab is written down with its process; sweep() (run by the long-lived
// watcher every 10 min) closes the ones whose process is gone, through Chrome's own HTTP endpoint (Playwright can hang on these Chromes).
const fs = require('fs');
const path = require('path');
const FILE = path.join(__dirname, 'data', 'tmp-tabs.json');
const read = () => { try { return JSON.parse(fs.readFileSync(FILE, 'utf8')); } catch { return []; } };
const save = (l) => { try { fs.mkdirSync(path.dirname(FILE), { recursive: true }); fs.writeFileSync(FILE, JSON.stringify(l)); } catch {} };
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };

async function register(page, port) {
  try {
    const s = await page.context().newCDPSession(page);
    const id = (await s.send('Target.getTargetInfo')).targetInfo.targetId;
    await s.detach().catch(() => {});
    save([...read(), { port: Number(port), id, pid: process.pid, at: Date.now() }]);
  } catch { /* not worth failing the script for */ }
}

async function sweep() {
  const keep = [];
  for (const t of read()) {
    if (alive(t.pid) && Date.now() - t.at < 6 * 3600e3) { keep.push(t); continue; }
    await fetch('http://127.0.0.1:' + t.port + '/json/close/' + t.id, { signal: AbortSignal.timeout(5000) }).catch(() => {});
  }
  save(keep);
}

module.exports = { register, sweep };
