import type { Page } from 'playwright';
import { indexOfCrlf } from './natsMirror';
import { postEntryCapture } from './client';

// The price path right after a call, from pump.fun's own live trade stream (NATS "UNIFIED" instance, subject
// unifiedTradeEvent.processed.<mint>: the stream a coin page draws its trades from). The backend asks for it (POST /watch on the control
// API) when a tracked FOMO trader posts a thesis or buys on Solana, and this sidecar asks itself for every pump.fun callout. For 10
// minutes after the call every trade of the coin is recorded; then each call gets a compressed path posted to the backend, which the
// trader ratings use to replay a follower who buys ~2 s after the call (the candle route is too rate-limited for 1-second bars).
// It connects like natsMirror.ts does, with what the page hands its NATS worker (window.__natsUnified, captured in index.ts), on ONE
// connection of its own: nothing here touches the alerts stream, and every failure is caught and logged.

interface MinimalWebSocket {
  binaryType: string;
  onmessage: ((ev: { data: unknown }) => void) | null;
  onclose: (() => void) | null;
  onerror: (() => void) | null;
  send(data: string): void;
  close(): void;
}
const WS = (globalThis as unknown as { WebSocket?: new (url: string) => MinimalWebSocket }).WebSocket;

interface InstanceSettings { servers?: string; user?: string; pass?: string }
interface PageNats { unified: InstanceSettings | null; unifiedJwt: string | null; core: InstanceSettings | null }

const DEFAULT_UNIFIED_URL = 'unified-prod.nats.realtime.pump.fun';
const WINDOW_MS = 10 * 60_000;
const MAX_SUBS = 200;
const MAX_TRADES_PER_MINT = 20_000;
const MAX_POINTS = 400;
const PING_MS = 20_000;

export interface CapturedTrade { t: number; slot: string; p: number; mc: number | null; at: number }
export interface EntryPoint { t: number; p: number; mc: number | null }

interface Call { callMs: number; key: string }
interface Watch {
  mint: string;
  sid: number;
  calls: Call[];
  endAt: number;
  trades: CapturedTrade[];
  seen: Set<string>;
  timer: NodeJS.Timeout | null;
  startedAt: number;
}

// Which trades of a call's window are kept: every new running high or low, the last trade of each 5 s, the first trade of each of
// the first 5 seconds after the call, and the last trade at or before the call (when we were already listening). Capped, oldest kept.
export function compressPath(trades: CapturedTrade[], callMs: number): EntryPoint[] {
  const win = trades.filter((x) => x.t >= callMs - 60_000 && x.t <= callMs + WINDOW_MS).sort((a, b) => a.t - b.t || (a.slot < b.slot ? -1 : a.slot > b.slot ? 1 : 0));
  if (win.length === 0) return [];
  const keep = new Set<number>();
  let pre = -1;
  win.forEach((x, i) => { if (x.t <= callMs) pre = i; });
  if (pre >= 0) keep.add(pre);
  let hi = -Infinity, lo = Infinity;
  const firstOfSecond = new Set<number>();
  win.forEach((x, i) => {
    if (x.p > hi) { hi = x.p; keep.add(i); }
    if (x.p < lo) { lo = x.p; keep.add(i); }
    if (x.t >= callMs) {
      const sec = Math.floor((x.t - callMs) / 1000);
      if (sec < 5 && !firstOfSecond.has(sec)) { firstOfSecond.add(sec); keep.add(i); }
    }
    const bucket = Math.floor((x.t - callMs) / 5000);
    const next = win[i + 1];
    if (!next || Math.floor((next.t - callMs) / 5000) !== bucket) keep.add(i);
  });
  let idx = [...keep].sort((a, b) => a - b);
  if (idx.length > MAX_POINTS) {
    const early = idx.filter((i) => win[i].t <= callMs + 10_000);
    const rest = idx.filter((i) => win[i].t > callMs + 10_000);
    const room = Math.max(0, MAX_POINTS - early.length);
    const step = rest.length / Math.max(1, room);
    idx = early.concat(room > 0 ? Array.from({ length: room }, (_, k) => rest[Math.min(rest.length - 1, Math.floor(k * step))]) : []);
    idx = [...new Set(idx)].sort((a, b) => a - b).slice(0, MAX_POINTS);
  }
  return idx.map((i) => ({ t: win[i].t, p: win[i].p, mc: win[i].mc }));
}

export interface TradeWatcher {
  watch(mint: string, callMs: number, key: string): boolean;
  describe(): string;
  stop(): void;
}

export function startTradeWatch(opts: { page: () => Page | null; log: (m: string) => void }): TradeWatcher {
  const { log } = opts;
  const watches = new Map<string, Watch>();     // by mint, oldest first
  const bySid = new Map<number, Watch>();
  let ws: MinimalWebSocket | null = null;
  let connected = false;
  let connecting = false;
  let infoSeen = false;
  let buf: Uint8Array = new Uint8Array(0);
  let sidCounter = 0;
  let pingsOut = 0;
  let attempt = 0;
  let retryTimer: NodeJS.Timeout | null = null;
  let trades = 0;
  let credsLogged = false;

  async function readPage(): Promise<PageNats> {
    const page = opts.page();
    const empty: PageNats = { unified: null, unifiedJwt: null, core: null };
    if (!page) return empty;
    const s = await page.evaluate('JSON.stringify({ unified: window.__natsUnified || null, unifiedJwt: window.__natsUnifiedJwt || null, core: window.__natsCore || null })').catch(() => null);
    try { return JSON.parse(String(s)) as PageNats; } catch { return empty; }
  }

  const send = (s: string): void => { try { ws?.send(s); } catch { /* closing */ } };

  function retry(ms?: number): void {
    if (retryTimer || watches.size === 0) return;
    const wait = ms ?? Math.min(60_000, 2_000 * 2 ** Math.min(attempt, 5));
    attempt++;
    retryTimer = setTimeout(() => { retryTimer = null; void connect(); }, wait);
  }

  async function connect(): Promise<void> {
    if (ws || connecting || !WS || watches.size === 0) return;
    connecting = true;
    try {
      const nats = await readPage();
      // The UNIFIED instance's own login from the worker's 'configs' message. If the page has not shown one, the CORE login on the
      // UNIFIED server (the same public subscriber mechanism) is the only thing left to try.
      const own = nats.unified;
      const creds = own ?? nats.core;
      if (!creds || (!nats.unifiedJwt && creds.user === undefined)) { retry(15_000); return; }
      const server = (own?.servers?.split(',')[0]?.trim()) || DEFAULT_UNIFIED_URL;
      if (!credsLogged) { credsLogged = true; log(`[tradewatch] using the ${own ? 'UNIFIED' : 'CORE'} login on ${server.replace(/^(?:wss?|nats|tls):\/\//, '')}`); }
      const sock = new WS(`wss://${server.replace(/^(?:wss?|nats|tls):\/\//, '')}`);
      ws = sock; buf = new Uint8Array(0); infoSeen = false; connected = false; pingsOut = 0;
      sock.binaryType = 'arraybuffer';
      sock.onmessage = (ev) => { try { data(ev.data, nats, creds); } catch (e) { log(`[tradewatch] read error: ${String(e).slice(0, 120)}`); } };
      sock.onclose = () => { if (ws === sock) { ws = null; connected = false; retry(); } };
      sock.onerror = () => { /* onclose follows */ };
    } catch (e) {
      ws = null; retry();
    } finally { connecting = false; }
  }

  function data(d: unknown, nats: PageNats, creds: InstanceSettings): void {
    const chunk = typeof d === 'string' ? new TextEncoder().encode(d) : new Uint8Array(d as ArrayBuffer);
    const b = new Uint8Array(buf.length + chunk.length);
    b.set(buf); b.set(chunk, buf.length);
    buf = b;
    for (;;) {
      const nl = indexOfCrlf(buf);
      if (nl < 0) return;
      const line = new TextDecoder().decode(buf.subarray(0, nl));
      const m = /^(H?MSG) (\S+) (\S+)(?: (\S+))? (\d+)(?: (\d+))?$/.exec(line);
      if (m) {
        const hdr = m[1] === 'HMSG' ? +m[5] : 0;
        const total = m[1] === 'HMSG' ? +m[6] : +m[5];
        if (buf.length < nl + 2 + total + 2) return;
        const payload = new TextDecoder().decode(buf.subarray(nl + 2 + hdr, nl + 2 + total));
        buf = buf.subarray(nl + 2 + total + 2);
        message(+m[3], payload);
        continue;
      }
      buf = buf.subarray(nl + 2);
      if (line.startsWith('INFO ')) {
        if (infoSeen) continue;   // only the first INFO gets a CONNECT
        infoSeen = true;
        const base = { verbose: false, pedantic: false, tls_required: false, name: '', lang: 'pumpfun-worker', version: '1', protocol: 1, headers: true, no_responders: true };
        send(`CONNECT ${JSON.stringify(nats.unifiedJwt ? { ...base, auth_token: nats.unifiedJwt } : { ...base, user: creds.user, pass: creds.pass })}\r\nPING\r\n`);
      } else if (line === 'PONG') {
        pingsOut = 0;
        if (!connected) { connected = true; attempt = 0; for (const w of watches.values()) subscribe(w); }
      } else if (line === 'PING') send('PONG\r\n');
      else if (line.startsWith('-ERR')) {
        log(`[tradewatch] server error: ${line.slice(0, 120)}`);
        if (/authorization|authentication|permissions/i.test(line)) { attempt = Math.max(attempt, 5); ws?.close(); }
      }
    }
  }

  function message(sid: number, payload: string): void {
    const w = bySid.get(sid);
    if (!w) return;
    let j: unknown;
    try { j = JSON.parse(payload); if (typeof j === 'string') j = JSON.parse(j); } catch { return; }
    for (const e of Array.isArray(j) ? j : [j]) {
      const x = e as { slotIndexId?: unknown; timestamp?: unknown; priceUsd?: unknown; marketCapUsd?: unknown; mintAddress?: unknown };
      if (!x || typeof x !== 'object') continue;
      if (typeof x.mintAddress === 'string' && x.mintAddress !== w.mint) continue;
      const p = Number(x.priceUsd);
      const t = typeof x.timestamp === 'number' ? (x.timestamp < 1e12 ? x.timestamp * 1000 : x.timestamp) : Date.parse(String(x.timestamp));
      if (!(p > 0) || !Number.isFinite(t)) continue;
      const slot = String(x.slotIndexId ?? '');
      const id = slot || `${t}:${p}`;
      if (w.seen.has(id) || w.trades.length >= MAX_TRADES_PER_MINT) continue;
      w.seen.add(id);
      const mc = Number(x.marketCapUsd);
      w.trades.push({ t, slot, p, mc: mc > 0 ? mc : null, at: Date.now() });
      trades++;
    }
  }

  function subscribe(w: Watch): void {
    if (!connected) return;
    w.sid = ++sidCounter;
    bySid.set(w.sid, w);
    send(`SUB unifiedTradeEvent.processed.${w.mint} ${w.sid}\r\n`);
  }

  function finish(w: Watch, why: string): void {
    if (watches.get(w.mint) !== w) return;
    watches.delete(w.mint);
    if (w.timer) clearTimeout(w.timer);
    if (w.sid) { bySid.delete(w.sid); if (connected) send(`UNSUB ${w.sid}\r\n`); }
    if (watches.size === 0) { try { ws?.close(); } catch { /* closed */ } ws = null; connected = false; }
    void (async () => {
      for (const c of w.calls) {
        try {
          const path = compressPath(w.trades, c.callMs);
          if (path.length === 0) { log(`[tradewatch] ${w.mint.slice(0, 8)} ${c.key}: no trades in the window (${why})`); continue; }
          const first = w.trades.reduce((m, x) => Math.min(m, x.t), Infinity);
          const ok = await postEntryCapture({ mint: w.mint, callMs: c.callMs, key: c.key, firstTradeMs: first, trades: path });
          log(`[tradewatch] ${w.mint.slice(0, 8)} ${c.key}: ${w.trades.length} trades, ${path.length} points, first at +${first - c.callMs} ms, posted=${ok} (${why})`);
        } catch (e) { log(`[tradewatch] ${w.mint.slice(0, 8)} post failed: ${String(e).slice(0, 120)}`); }
      }
    })();
  }

  const pingTimer = setInterval(() => {
    if (!ws || !connected) return;
    if (pingsOut >= 2) { try { ws.close(); } catch { /* closed */ } return; }
    pingsOut++;
    send('PING\r\n');
  }, PING_MS);
  if (!WS) log('[tradewatch] this Node has no built-in WebSocket (needs Node 22+), trade watch off');

  return {
    watch(mint, callMs, key) {
      try {
        if (!WS || !/^[1-9A-HJ-NP-Za-km-z]{32,44}$/.test(mint) || !Number.isFinite(callMs)) return false;
        let w = watches.get(mint);
        if (w) {
          if (w.calls.some((c) => c.key === key)) return true;
          w.calls.push({ callMs, key });
        } else {
          while (watches.size >= MAX_SUBS) { const oldest = watches.values().next().value as Watch; finish(oldest, 'dropped, too many'); }
          w = { mint, sid: 0, calls: [{ callMs, key }], endAt: 0, trades: [], seen: new Set(), timer: null, startedAt: Date.now() };
          watches.set(mint, w);
          subscribe(w);
          void connect();
        }
        w.endAt = Math.max(...w.calls.map((c) => c.callMs)) + WINDOW_MS;
        if (w.timer) clearTimeout(w.timer);
        const wk = w;
        wk.timer = setTimeout(() => finish(wk, 'window over'), Math.max(1_000, w.endAt - Date.now()));
        return true;
      } catch (e) { log(`[tradewatch] watch failed: ${String(e).slice(0, 120)}`); return false; }
    },
    describe: () => `tradewatch ${watches.size} coins, ${connected ? 'connected' : 'not connected'}, ${trades} trades`,
    stop() { clearInterval(pingTimer); if (retryTimer) clearTimeout(retryTimer); for (const w of [...watches.values()]) if (w.timer) clearTimeout(w.timer); try { ws?.close(); } catch { /* closed */ } },
  };
}
