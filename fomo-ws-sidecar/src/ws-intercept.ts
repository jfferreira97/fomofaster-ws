import type { Page } from 'playwright';
import { appendFile, mkdirSync } from 'fs';
import { join } from 'path';

const ts = () => { const d = new Date(); return `[${new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().replace('T', ' ').slice(0, 19)}]`; };
import { transformFrame, type StructuredNotificationRequest } from './transform';
import { insertEvent } from './db';
import { postPerp } from './client';

// Perp events exactly as FOMO sends them, one per line (kept on this machine, not in git).
const LOG_DIR = join(__dirname, '..', 'logs');
mkdirSync(LOG_DIR, { recursive: true });
const logPerp = (payload: Record<string, unknown>) =>
  appendFile(join(LOG_DIR, 'perp-events.jsonl'), JSON.stringify({ at: new Date().toISOString(), payload }) + '\n', () => { /* best effort */ });

export interface WsTapHooks {
  /** A fomo.family WebSocket opened. */
  onTapOpen?: () => void;
  /** A fomo.family WebSocket closed. */
  onTapClose?: () => void;
  /** A trade frame reached this page (called before the dedup, so two pages receiving the same trade both report it). */
  onSeen?: (tradeId: string) => void;
}

export function attachWsInterceptor(
  page: Page,
  onTrade: (req: StructuredNotificationRequest) => Promise<void>,
  hooks: WsTapHooks = {}
): void {
  page.on('websocket', (ws) => {
    const isTap = ws.url().includes('fomo.family');
    console.log(`${ts()} [intercept] WebSocket opened: ${ws.url()}`);
    if (isTap) hooks.onTapOpen?.();

    ws.on('framereceived', (frame) => {
      const raw = typeof frame.payload === 'string' ? frame.payload : null;
      if (!raw) return;
      let msg: Record<string, unknown>;
      try {
        msg = JSON.parse(raw) as Record<string, unknown>;
      } catch {
        return; // binary or non-JSON frame
      }

      // Only care about trading_activity data events
      if (msg.type !== 'data' || msg.topicType !== 'trading_activity') return;

      const payload = msg.payload as Record<string, unknown> | undefined;
      if (!payload) return;
      hooks.onSeen?.(String(payload.tradeId ?? payload.id ?? ''));
      // Perps go as they came to the backend's own perps service, which reads, merges and deduplicates them.
      if (String(payload.type).startsWith('perp_')) {
        logPerp(payload);
        void postPerp(payload);
        return;
      }

      // Archive only once we know this frame is a real, non-duplicate trade — transformFrame's
      // own dedup (markSeen) rejects WS-reconnect replays of trades already handled, and
      // archiving those anyway (the old behavior) is exactly what filled WsEvents with rows
      // that legitimately went out fine but could never be matched back and marked handled.
      const req = transformFrame(payload);
      if (req) {
        insertEvent(payload);
        onTrade(req).catch((err) =>
          console.error(`${ts()} [intercept] onTrade error:`, err)
        );
      }
    });

    ws.on('close', () => {
      console.log(`${ts()} [intercept] WebSocket closed: ${ws.url()}`);
      if (isTap) hooks.onTapClose?.();
    });
  });
}
