const ts = () => { const d = new Date(); return `[${new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().replace('T', ' ').slice(0, 19)}]`; };

const BACKEND_URL = process.env.BACKEND_URL ?? 'http://127.0.0.1:8000';

export interface StructuredPumpNotificationRequest {
  externalId: string;
  kind: 'callout' | 'repost' | 'reply';
  actorHandle: string;
  actorUserId?: string | null;
  coinMint: string;
  chainId: number;
  symbol: string;
  marketCap?: number | null;
  originalAuthorHandle?: string | null;
  thesis?: string | null;
  positionCostBasisUsd?: number | null;
  replyContent?: string | null;
  createdAt: string;
}

export async function postPumpEvent(rawPayload: Record<string, unknown>): Promise<boolean> {
  try {
    const res = await fetch(`${BACKEND_URL}/api/pump-events`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(rawPayload),
    });
    const body = await res.json() as { accepted: boolean; reason?: string };
    return body.accepted;
  } catch (err) {
    console.error(`${ts()} [client] ❌ POST /api/pump-events failed:`, err);
    return false;
  }
}

export async function postStructuredPump(req: StructuredPumpNotificationRequest): Promise<void> {
  try {
    const res = await fetch(`${BACKEND_URL}/api/notifications/pump-structured`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(req),
    });
    const body = await res.json() as { accepted: boolean; reason?: string };
    if (body.accepted) {
      console.log(`${ts()} [client] ✅ accepted ${req.kind} externalId=${req.externalId} (${req.symbol} @${req.actorHandle})`);
    } else {
      console.log(`${ts()} [client] skipped externalId=${req.externalId}: ${body.reason}`);
    }
  } catch (err) {
    console.error(`${ts()} [client] ❌ POST /api/notifications/pump-structured failed for externalId=${req.externalId}:`, err);
  }
}

// A buy/sell by a followed pump.fun trader (pump's counterpart to FOMO's swap_buy / swap_sell).
export interface StructuredPumpTradeRequest {
  externalId: string;   // the trade's tx signature
  actorHandle: string;
  actorUserId?: string | null;
  coinMint: string;
  chainId: number;
  symbol: string;
  marketCap?: number | null;
  isBuy: boolean;
  amountUsd: number;
  createdAt: string;
  // stage stamps for the dashboard's Monitoring tab
  recvAtMs?: number;          // when this process received it (unix ms)
  via?: 'stream' | 'rest';    // live stream or the slower poll
}

export async function postPumpTrade(req: StructuredPumpTradeRequest): Promise<void> {
  try {
    const res = await fetch(`${BACKEND_URL}/api/notifications/pump-trade`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(req),
    });
    const body = await res.json() as { accepted: boolean; reason?: string; mode?: string };
    console.log(`${ts()} [client] ${body.accepted ? '✅ accepted' : 'skipped'} pump ${req.isBuy ? 'buy' : 'sell'} ${req.symbol} @${req.actorHandle} $${req.amountUsd}${body.mode ? ` [${body.mode}]` : ''}${body.reason ? ` (${body.reason})` : ''}`);
  } catch (err) {
    console.error(`${ts()} [client] ❌ POST /api/notifications/pump-trade failed for tx=${req.externalId}:`, err);
  }
}

/** A perp trade by a followed trader, exactly as pump.fun sent it (see perps.ts). */
export async function postPerp(payload: unknown, recvAtMs: number): Promise<void> {
  try {
    await fetch(`${BACKEND_URL}/api/notifications/perp`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ platform: 'Pump', recvAtMs, payload }),
    });
  } catch (err) {
    console.error(`${ts()} [client] ❌ POST /api/notifications/perp failed:`, String(err).slice(0, 160));
  }
}

// What the sidecar says about itself with each heartbeat, for the backend's watchdog. A sidecar that is running but logged out
// sends heartbeats all the same: on 2026-11-18 that went unseen for 8 hours, so the heartbeat now says whether the login works.
export interface SidecarStatus {
  state: 'ok' | 'logged_out';
  since?: string | null;       // when the current problem began (ISO), null while all is well
  detail?: string | null;
  // The site's cookies that have an expiry: name, domain and expiry only, never the value. The backend finds the login cookie
  // among them and warns a few days before it runs out.
  cookies?: { name: string; domain: string; expires: number }[];
}

export async function heartbeat(status?: SidecarStatus): Promise<void> {
  try {
    await fetch(`${BACKEND_URL}/api/sidecar/heartbeat?source=pump-ws-sidecar`, {
      method: 'POST',
      ...(status ? { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(status) } : {}),
    });
  } catch {
    console.warn(`${ts()} [client] ❌ heartbeat POST failed — backend unreachable?`);
  }
}

// A call's price path from the live trade stream (tradeWatch.ts), for the backend's follower replay. Never throws.
export async function postEntryCapture(body: { mint: string; callMs: number; key: string; firstTradeMs: number; trades: { t: number; p: number; mc: number | null }[] }): Promise<boolean> {
  for (let attempt = 0; attempt < 2; attempt++) {
    try {
      const res = await fetch(`${BACKEND_URL}/api/internal/entry-capture`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
        signal: AbortSignal.timeout(15_000),
      });
      if (res.ok) return true;
    } catch { /* retry once */ }
    await new Promise((r) => setTimeout(r, 3_000));
  }
  return false;
}
