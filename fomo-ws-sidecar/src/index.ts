import { chromium } from 'playwright';
import { attachWsInterceptor } from './ws-intercept';
import { existsSync, mkdirSync, unlinkSync } from 'fs';
import { join } from 'path';
import { postStructured, heartbeat } from './client';
import { startControlServer } from './control';

const ts = () => { const d = new Date(); return `[${new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().replace('T', ' ').slice(0, 19)}] [${ACCOUNT_NAME}]`; };

const HEADLESS = process.env.HEADLESS === 'true';
// Each fomo.family account (distinct followings, no overlap) gets its own persistent
// profile dir so multiple accounts can run concurrently as separate processes, all
// posting to the same backend. Defaults preserve the original single-session setup.
const PROFILE_DIR = process.env.PROFILE_DIR ?? './chromium-profile';
const ACCOUNT_NAME = process.env.ACCOUNT_NAME ?? 'default';
const FOMO_URL = 'https://fomo.family/';
const HEARTBEAT_INTERVAL_MS = 30_000;
// Renderer health check: a crashed ("Aw, Snap!") page rejects evaluate() with "Target crashed"
const PROBE_INTERVAL_MS = 15_000;
const PROBE_TIMEOUT_MS = 10_000;
const PROBE_FAILURES_BEFORE_RELOAD = 3;
// A page left open for days keeps growing, and reloading it in place does not give the memory back. So the page is ROTATED: a second page
// opens and starts receiving the trades while the first keeps working, and only when the new one is really receiving does the old one close
// (its process, and the memory in it, goes away). This sidecar has no fallback poll, which is exactly why the old page is never closed first.
// A trade received by both pages is posted once (transformFrame's dedup by trade id).
const PAGE_REFRESH_MS = (Number(process.env.PAGE_REFRESH_HOURS) || 12) * 60 * 60_000;
const ROTATE_WAIT_MS = 20 * 60_000;
// Two pages must never be open while the login token (1 h) is renewed: on the pump.fun sidecar both renewed it at once and the login was
// ended for good. A rotation starts only with this much of the token left, and gives up well before it runs out.
const TOKEN_NEEDED_MS = 25 * 60_000;
const TOKEN_MARGIN_MS = 12 * 60_000;
const ROTATE_RETRY_MS = 60 * 60_000;
const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));
// Follows on request (control.ts) go through the page that is current right now; null while there is none.
const CONTROL_PORT = Number(process.env.CONTROL_PORT) || 0;
let livePage: import('playwright').Page | null = null;

// One browser session; returns when a full relaunch is needed (main() handles that)
async function session(firstRun: boolean): Promise<void> {
  console.log(`${ts()} [main] launching browser (headless=%s)`, HEADLESS);

  const context = await chromium.launchPersistentContext(PROFILE_DIR, {
    channel: 'chrome',
    headless: HEADLESS,
    args: [
      '--disable-blink-features=AutomationControlled',
      // This box is a Hyper-V VM with no real GPU (only the virtual Hyper-V/RDP
      // adapters) — letting Chrome try to use one crashes the GPU process, which
      // cascades into renderer crashes and an endless recover()-reload loop.
      '--disable-gpu',
      '--disable-software-rasterizer',
      '--disable-gpu-compositing',
    ],
    ignoreDefaultArgs: ['--enable-automation'],
  });

  // The page is only listened to: pictures, video and fonts are refused before they download (the trade feed's token and avatar images
  // otherwise fill the tab). Network sockets and the app's own requests are not touched. FOMO_LEAN_PAGE=0 turns it off.
  if (process.env.FOMO_LEAN_PAGE !== '0') {
    await context.route('**/*', (route) => {
      const t = route.request().resourceType();
      if (t === 'image' || t === 'media' || t === 'font') void route.abort(); else void route.continue();
    });
  }

  let hbInterval: NodeJS.Timeout | undefined;
  let cookieInterval: NodeJS.Timeout | undefined;
  let probeInterval: NodeJS.Timeout | undefined;
  let refreshTimer: NodeJS.Timeout | undefined;
  let triggerInterval: NodeJS.Timeout | undefined;
  // Set once this session is over. A rotation still running at that moment used to schedule the next one for a browser that no longer
  // existed, and then failed every 10 minutes for as long as the process lived.
  let ended = false;

  try {
    let page = context.pages()[0] ?? await context.newPage();
    // Trades seen by each page while two pages overlap during a rotation (null the rest of the time): the evidence that nothing is lost.
    let overlap: { oldPage: import('playwright').Page; old: Set<string>; neu: Set<string> } | null = null;
    const seenBy = (p: import('playwright').Page, id: string) => { const o = overlap; if (o) (p === o.oldPage ? o.old : o.neu).add(id); };
    const firstPage = page;

    let recovering = false;
    // Open fomo.family sockets, counted per page. Closing a page does not fire its sockets' close events (no "WebSocket closed" ever
    // follows a rotation's "old page closed" in the log), so one global counter only grew; a closed page simply stops counting here.
    const taps = new Map<import('playwright').Page, number>();
    const tapOpened = (p: import('playwright').Page) => { taps.set(p, (taps.get(p) ?? 0) + 1); };
    const tapClosed = (p: import('playwright').Page) => { taps.set(p, Math.max(0, (taps.get(p) ?? 0) - 1)); };
    const liveTaps = () => { let n = 0; for (const [p, c] of taps) { if (p.isClosed()) taps.delete(p); else n += c; } return n; };
    // Since when no page has had a fomo.family socket open (null while one has). A page whose login ran out opens none: on 2026-11-18
    // every socket closed at once and none came back for 10 hours, while the heartbeats kept saying all was well.
    let noTapSince: number | null = null;

    let endSession!: (reason: string) => void;
    const sessionEnded = new Promise<string>((resolve) => { endSession = resolve; });

    // Log-only: the page reconnects its own WS, we never reload speculatively
    attachWsInterceptor(page, postStructured, {
      onSeen: (id) => seenBy(firstPage, id),
      onTapOpen: () => {
        tapOpened(firstPage);
        console.log(`${ts()} [main] tap WS open (${liveTaps()} active)`);
      },
      onTapClose: () => {
        tapClosed(firstPage);
        console.warn(`${ts()} [main] tap WS closed (${liveTaps()} active) — page should reconnect on its own`);
      },
    });

    const gotoFeed = async () => {
      await page.goto(FOMO_URL, { waitUntil: 'domcontentloaded' });
    };

    console.log(`${ts()} [main] navigating to`, FOMO_URL);
    await gotoFeed();
    livePage = page;

    if (firstRun) {
      // On first run the session won't exist — give the user time to log in manually.
      // After that the chromium-profile persists the session and this resolves instantly.
      // The trade WebSocket opening is proof enough that the session works: waiting only for some text on the page once ran out
      // on a page that was fine, and exiting here took the whole sidecar (and every FOMO alert) down. It never exits any more.
      const deadline = Date.now() + 300_000;
      let loggedIn = false;
      while (Date.now() < deadline && !loggedIn) {
        loggedIn = liveTaps() > 0 || await page.locator('text=/following|alerts|feed/i').first().isVisible().catch(() => false);
        if (!loggedIn) await sleep(2_000);
      }
      if (!loggedIn) console.warn(`${ts()} [main] ⚠️ login not confirmed after 5 minutes, carrying on anyway`);
    }

    // Reload the tab in place (fresh renderer); escalate to full relaunch if even that fails
    const recover = async (reason: string) => {
      if (recovering) return;
      recovering = true;
      console.warn(`${ts()} [main] recovering page (${reason})...`);
      try {
        await gotoFeed();
        console.log(`${ts()} [main] ✅ page recovered`);
      } catch (err) {
        console.error(`${ts()} [main] in-place recovery failed, relaunching browser:`, err);
        endSession(`in-place recovery failed after: ${reason}`);
      } finally {
        recovering = false;
      }
    };

    // Only the CURRENT page matters: the old one is closed on purpose during a rotation, and a page that never became current is ignored.
    const watch = (p: import('playwright').Page) => {
      p.on('crash', () => { if (p === page) void recover('page crashed (crash event)'); });
      p.on('close', () => { if (p === page) endSession('page closed'); });
    };
    watch(page);
    context.on('close', () => endSession('browser closed'));

    // The site's cookies that carry an expiry (name, domain, expiry: never the value), re-read every 10 minutes for the heartbeat.
    // Privy (FOMO's login provider) may keep its own on privy.io, so those count too.
    let siteCookies: { name: string; domain: string; expires: number }[] = [];
    const readCookies = async (logThem: boolean) => {
      try {
        const all = await context.cookies();
        siteCookies = all.filter((c) => { const d = c.domain.replace(/^\./, ''); return c.expires > 0 && (d.endsWith('fomo.family') || d.endsWith('privy.io')); })
          .slice(0, 100).map((c) => ({ name: c.name, domain: c.domain, expires: Math.round(c.expires) }));
        if (logThem) console.log(`${ts()} [main] fomo.family cookies with an expiry: ${siteCookies.map((c) => `${c.name}@${c.domain} until ${new Date(c.expires * 1000).toISOString().slice(0, 16)}`).join(', ') || 'none'}`);
      } catch (err) { console.warn(`${ts()} [main] could not read the cookies: ${String(err).split('\n')[0]}`); }
    };
    void readCookies(true);   // not awaited: a stuck browser call must not hold up the heartbeat and the rotations below
    cookieInterval = setInterval(() => { void readCookies(false); }, 10 * 60_000);

    hbInterval = setInterval(() => {
      // Two minutes without any fomo.family socket on a live page: a page that lost its login (a short reconnect never takes that long).
      if (liveTaps() > 0) noTapSince = null; else noTapSince ??= Date.now();
      const dead = noTapSince !== null && Date.now() - noTapSince >= 120_000;
      heartbeat({
        state: dead ? 'no_connection' : 'ok',
        since: dead ? new Date(noTapSince!).toISOString() : null,
        detail: dead ? 'the page has no live connection to fomo.family (usually the login ran out)' : null,
        cookies: siteCookies,
      }).catch(() => {});
    }, HEARTBEAT_INTERVAL_MS);

    // Health check — backstop in case the crash event never fires
    let probeFailures = 0;
    let probing = false;
    probeInterval = setInterval(() => {
      if (recovering || probing) return;
      probing = true;
      void (async () => {
        try {
          await Promise.race([
            page.evaluate('1'),
            new Promise((_, reject) =>
              setTimeout(() => reject(new Error('probe timed out')), PROBE_TIMEOUT_MS)),
          ]);
          probeFailures = 0;
        } catch (err) {
          const msg = String(err);
          if (/crash/i.test(msg)) {
            void recover('renderer crashed (health check)');
            return;
          }
          if (/context or browser has been closed/i.test(msg)) {
            endSession('browser closed (probe)');
            return;
          }
          probeFailures++;
          console.warn(`${ts()} [main] health check failed (${probeFailures}/${PROBE_FAILURES_BEFORE_RELOAD}): ${msg}`);
          if (probeFailures >= PROBE_FAILURES_BEFORE_RELOAD) {
            probeFailures = 0;
            void recover('page unresponsive');
          }
        } finally {
          probing = false;
        }
      })();
    }, PROBE_INTERVAL_MS);

    let rotating = false;
    const tokenLeftMs = async (): Promise<number | null> => {
      try {
        const c = (await context.cookies()).filter((x) => x.name === 'privy-token' && x.domain.endsWith('fomo.family') && x.expires > 0)[0];
        return c ? c.expires * 1000 - Date.now() : null;
      } catch { return null; }
    };
    // Set when a rotation was put off for the token: when to try again.
    let postponedMs = 0;
    const rotatePage = async (why: string): Promise<boolean> => {
      if (rotating || recovering || ended) return false;
      rotating = true;
      postponedMs = 0;
      const left = await tokenLeftMs();
      if (left !== null && left < TOKEN_NEEDED_MS) {
        postponedMs = Math.max(0, left) + 5 * 60_000;
        console.log(`${ts()} [rotate] postponed (${why}): the login token is renewed within ${Math.max(0, Math.round(left / 60_000))} min`);
        rotating = false;
        return false;
      }
      const waitMs = left === null ? 120_000 : Math.min(ROTATE_WAIT_MS, left - TOKEN_MARGIN_MS);
      const old = page;
      let fresh: import('playwright').Page | undefined;
      try {
        console.log(`${ts()} [rotate] start (${why}): a second page opens while the first keeps working`);
        overlap = { oldPage: old, old: new Set(), neu: new Set() };
        fresh = await context.newPage();
        const freshPage = fresh;
        let freshTaps = 0;
        watch(fresh);
        attachWsInterceptor(fresh, postStructured, {
          onSeen: (id) => seenBy(freshPage, id),
          onTapOpen: () => { freshTaps++; tapOpened(freshPage); console.log(`${ts()} [rotate] new page: tap WS open`); },
          onTapClose: () => { freshTaps = Math.max(0, freshTaps - 1); tapClosed(freshPage); console.warn(`${ts()} [rotate] new page: tap WS closed`); },
        });
        await fresh.goto(FOMO_URL, { waitUntil: 'domcontentloaded' });
        // The new page must really be receiving trades before the old one is touched. In quiet hours the followed traders make one trade
        // every few minutes, so it gets a long time to show one; without a connection there is nothing to wait for.
        const startedAt = Date.now();
        while (Date.now() - startedAt < waitMs) {
          if (ended) throw new Error('the browser session ended meanwhile');
          const o = overlap;
          const elapsed = Date.now() - startedAt;
          if (freshTaps > 0 && o.neu.size >= 3 && elapsed >= 20_000) break;
          if (freshTaps > 0 && o.neu.size >= 1 && elapsed >= 45_000) break;
          if (freshTaps === 0 && elapsed >= 120_000) break;
          await sleep(1_000);
        }
        const o = overlap;
        if (freshTaps === 0 || o.neu.size === 0) throw new Error(`the new page was not receiving trades after ${Math.round((Date.now() - startedAt) / 1000)} s, the old page stays`);
        console.log(`${ts()} [rotate] new page is receiving (${o.neu.size} trades so far), both pages overlap a little longer`);
        await sleep(10_000);                       // both listen at once: nothing can fall between them
        if (freshTaps === 0) throw new Error('the new page lost its connection during the overlap, the old page stays');
        // Receiving is not enough: a page that no longer answers would be reloaded, and the browser relaunched, right after the switch.
        const answers = await Promise.race([freshPage.evaluate('1').then(() => true, () => false), sleep(PROBE_TIMEOUT_MS).then(() => false)]);
        if (!answers) throw new Error('the new page does not answer, the old page stays');
        const onlyOld = [...o.old].filter((id) => !o.neu.has(id)).length, onlyNew = [...o.neu].filter((id) => !o.old.has(id)).length;
        page = fresh;                              // from here on, the new page is the one that counts
        livePage = page;
        await old.close().catch(() => { /* already gone */ });
        console.log(`${ts()} [rotate] done: old page closed. During the overlap the old page saw ${o.old.size} trades, the new ${o.neu.size}, only-old ${onlyOld}, only-new ${onlyNew}`);
        return true;
      } catch (err) {
        console.warn(`${ts()} [rotate] given up, nothing lost: ${String(err).slice(0, 200)}`);
        if (fresh && page !== fresh) await fresh.close().catch(() => { /* already gone */ });
        return false;
      } finally {
        overlap = null;
        rotating = false;
      }
    };

    // Never on an exact clock: each rotation comes 80-120% of the interval after the last one. A failed one is retried in an hour: each
    // try keeps a second page, hundreds of MB, open.
    const scheduleRotation = (ms: number) => {
      refreshTimer = setTimeout(async () => {
        const ok = await rotatePage('scheduled');
        if (!ended) scheduleRotation(ok ? PAGE_REFRESH_MS * (0.8 + Math.random() * 0.4) : postponedMs || ROTATE_RETRY_MS);
      }, ms);
    };
    scheduleRotation(PAGE_REFRESH_MS * (0.8 + Math.random() * 0.4));

    // Manual trigger for tests and emergencies: create the file logs/rotate-now and the next check (5 s) rotates once.
    const triggerFile = join(__dirname, '..', 'logs', 'rotate-now');
    mkdirSync(join(__dirname, '..', 'logs'), { recursive: true });
    triggerInterval = setInterval(() => {
      if (!existsSync(triggerFile)) return;
      try { unlinkSync(triggerFile); } catch { /* gone already */ }
      void rotatePage('requested by file');
    }, 5_000);

    console.log(`${ts()} [main] Sidecar running — intercepting WS trade events`);

    const reason = await sessionEnded;
    console.warn(`${ts()} [main] session ended: ${reason}`);
  } finally {
    ended = true;
    livePage = null;
    if (hbInterval) clearInterval(hbInterval);
    if (cookieInterval) clearInterval(cookieInterval);
    if (probeInterval) clearInterval(probeInterval);
    if (refreshTimer) clearTimeout(refreshTimer);
    if (triggerInterval) clearInterval(triggerInterval);
    await context.close().catch(() => {});
  }
}

// Keep the sidecar alive forever — failed launches (e.g. locked profile) just retry
async function main(): Promise<void> {
  if (CONTROL_PORT) startControlServer(CONTROL_PORT, () => livePage, (m) => console.log(`${ts()} ${m}`));
  let firstRun = true;
  for (;;) {
    try {
      await session(firstRun);
      firstRun = false;
    } catch (err) {
      console.error(`${ts()} [main] session error:`, err);
    }
    console.log(`${ts()} [main] relaunching browser in 5s...`);
    await new Promise((resolve) => setTimeout(resolve, 5_000));
  }
}

main().catch((err) => {
  console.error(`${ts()} [main] Fatal error:`, err);
  process.exit(1);
});
