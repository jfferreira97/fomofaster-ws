// Playwright's connectOverCDP hangs on both Axiom Chromes (9334 since 2026-12-15, 9335 since 2026-12-16): this talks raw CDP to an
// axiom.trade tab that is already open there. It never opens or closes a tab: goto() and close() only exist so callers written for a
// Playwright page keep working. evaluate(fn, arg) runs fn(arg) in the page (with its Axiom cookies) and returns the value.
// A Chrome can hold several axiom.trade tabs, and Chrome freezes background ones: they still run plain code but never a timer or a
// fetch. Each tab is pinged with a timer and the first that answers is used.
async function axiomPage(port) {
  const list = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(10000) })).json();
  const tabs = list.filter((x) => x.type === 'page' && /^https:\/\/axiom\.trade\//.test(x.url));
  if (!tabs.length) throw new Error('no axiom.trade tab open on ' + port);
  for (const t of tabs) {
    const p = await open(t).catch(() => null);
    if (!p) continue;
    const alive = await Promise.race([p.evaluate(() => new Promise((r) => setTimeout(() => r(1), 50))).catch(() => 0), new Promise((r) => setTimeout(() => r(0), 5000))]);
    if (alive === 1) return p;
    await p.close();
  }
  throw new Error('no axiom.trade tab answered on ' + port);
}

async function open(t) {
  const ws = new WebSocket(t.webSocketDebuggerUrl);
  await new Promise((ok, no) => { ws.onopen = ok; ws.onerror = () => no(new Error('cdp socket failed')); });
  let id = 0; const wait = new Map();
  ws.onmessage = (m) => { const d = JSON.parse(m.data); if (d.id && wait.has(d.id)) { wait.get(d.id)(d); wait.delete(d.id); } };
  const send = (method, params) => new Promise((ok, no) => {
    const i = ++id; const timer = setTimeout(() => { wait.delete(i); no(new Error(method + ' timed out')); }, 60000);
    wait.set(i, (d) => { clearTimeout(timer); ok(d); });
    ws.send(JSON.stringify({ id: i, method, params }));
  });
  return {
    async evaluate(fn, arg) {
      const d = await send('Runtime.evaluate', { expression: `(${fn})(${JSON.stringify(arg === undefined ? null : arg)})`, awaitPromise: true, returnByValue: true });
      if (d.error || d.result?.exceptionDetails) throw new Error('evaluate: ' + JSON.stringify(d.error || d.result.exceptionDetails).slice(0, 200));
      return d.result.result.value;
    },
    waitForTimeout: (ms) => new Promise((r) => setTimeout(r, ms)),
    goto: async () => {},
    close: async () => { try { ws.close(); } catch {} },
  };
}
module.exports = { axiomPage };
