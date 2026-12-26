import { appendFile, mkdirSync } from 'fs';
import { join } from 'path';
import type { Page } from 'playwright';
import { postPerp } from './client';

// Perps on pump.fun are Hyperliquid positions: chainId 0, the coin is a market name ("BTC", "xyz:NVDA") and the trade carries a `perp`
// object (side, leverage, size, what is left). Prediction markets come with chainId 0 too, but their "coin" is a 0x id and they have none.
// The events are handed over as they came: the backend's perps service reads, merges and deduplicates them.
//
// The stream stops at 6 events per order, so a big order comes out smaller than it was. What the trader really holds after it is on
// their pump.fun profile (size, leverage, result, when it was opened), so that is read once per order and handed over next to the events.
const LOG_DIR = join(__dirname, '..', 'logs');
mkdirSync(LOG_DIR, { recursive: true });

export const isPerpTrade = (raw: unknown): boolean =>
  !!(raw as { trade?: { perp?: unknown } } | null)?.trade?.perp;

export const isPerpMarket = (chainId: unknown, mint: unknown): boolean =>
  chainId === 0 && typeof mint === 'string' && !/^0x/i.test(mint) && mint.length <= 24;

const log = (entry: Record<string, unknown>): void => {
  const at = new Date().toISOString();
  appendFile(join(LOG_DIR, `perps-${at.slice(0, 10)}.jsonl`), JSON.stringify({ at, ...entry }) + '\n', () => { /* best effort */ });
};

interface Position { coinMint?: string; isExited?: boolean; amountHeld?: number; perp?: { stateAsOf?: string | null; closedAt?: string | null; side?: string } }

// What a user holds (or held) in one perps market, as the site's own page asks for it. `closeTid` is the fill that closed a position: with
// it the answer is that finished position. Read-only, inside the logged-in page.
const POSITION_IN_PAGE = String.raw`async (path) => {
  const r = await fetch('https://frontend-api-v3.pump.fun/user-positions/' + path, { credentials: 'include', headers: { 'x-pump-source': 'WEB', 'x-pump-platform': 'web' } });
  let b = null; try { b = await r.json(); } catch (e) { /* no body */ }
  return { status: r.status, positions: (b && b.positions) || [], message: b && b.message };
}`;
export async function readPosition(page: Page, userId: string, coin: string, extra = ''): Promise<{ status: number; positions: Position[]; message?: string }> {
  const path = `${encodeURIComponent(userId)}?mints=${encodeURIComponent('hlcore:mainnet:' + coin)}&updatesLimit=0${extra}`;
  return (await page.evaluate(`(${POSITION_IN_PAGE})(${JSON.stringify(path)})`)) as { status: number; positions: Position[]; message?: string };
}

const CHECK_AT_MS = [300, 900, 1_700, 2_700, 4_000];   // after the order's first event, until the profile has caught up with it
const asked = new Map<string, number>();
let pausedUntil = 0;

async function checkPosition(orderKey: string, userId: string, coin: string, orderAt: number, shrinking: boolean, getPage: () => Page | null): Promise<void> {
  const t0 = Date.now();
  const answer = (ok: boolean, position: Position | null): void => { void postPerp({ kind: 'position', orderKey, ok, position }, Date.now()); };
  for (const at of CHECK_AT_MS) {
    await new Promise((r) => setTimeout(r, Math.max(0, t0 + at - Date.now())));
    const page = getPage();
    if (!page || Date.now() < pausedUntil) break;
    try {
      const r = await readPosition(page, userId, coin);
      if (r.status !== 200) {
        log({ orderKey, check: at, status: r.status, message: r.message });
        if (r.status === 429 || r.status === 403) { pausedUntil = Date.now() + 5 * 60_000; break; }
        continue;
      }
      const position = r.positions.find((p) => p.coinMint === coin && p.perp) ?? null;
      // A closed position is simply not listed any more; an open one says when it was last read.
      const fresh = position && !position.isExited ? Date.parse(position.perp?.stateAsOf ?? '') >= orderAt : shrinking;
      log({ orderKey, check: at, tookMs: Date.now() - t0 - at, fresh, position });
      if (!fresh) continue;
      answer(true, position && !position.isExited ? position : null);
      return;
    } catch (err) { log({ orderKey, check: at, error: String(err).slice(0, 160) }); }
  }
  answer(false, null);
}

export function handPerpTrade(raw: unknown, recvAtMs: number, getPage: () => Page | null): void {
  log({ payload: raw });
  void postPerp(raw, recvAtMs);
  const e = raw as { createdAt?: string; author?: { walletAddress?: string | null }; coin?: { mint?: string }; trade: { perp: { orderKey?: string; eventKind?: string } } };
  const orderKey = e.trade.perp.orderKey, orderAt = Date.parse(e.createdAt ?? '');
  if (!orderKey || !e.author?.walletAddress || !e.coin?.mint || !(Date.now() - orderAt < 60_000) || Date.now() - (asked.get(orderKey) ?? 0) < 8_000) return;
  asked.set(orderKey, Date.now());
  if (asked.size > 2_000) asked.delete(asked.keys().next().value as string);
  void checkPosition(orderKey, e.author.walletAddress, e.coin.mint, orderAt, /^(reduce|close)$/.test(e.trade.perp.eventKind ?? ''), getPage);
}
