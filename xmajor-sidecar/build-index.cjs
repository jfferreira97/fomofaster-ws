// Builds data/vipwatch/handle-index.json: X handle -> tokens that list that account as their twitter.
// Source: every token our traders touched (fomofaster TokenAges) looked up on DexScreener (30 per call).
const { DatabaseSync } = require('node:sqlite');
const fs = require('fs');
const path = require('path');
const DIR = path.join(__dirname, 'data');
const OUT = path.join(DIR, 'handle-index.json');
const DOUT = path.join(DIR, 'domain-index.json');
// hosts that are never a project's own site
const GENERIC = /(^|.)(x.com|twitter.com|t.me|telegram.(me|org)|youtube.com|youtu.be|github.com|medium.com|linktr.ee|pump.fun|dexscreener.com|dextools.io|birdeye.so|gmgn.ai|axiom.trade|four.meme|bonk.fun|tiktok.com|instagram.com|facebook.com|reddit.com|discord.(gg|com)|google.com|wikipedia.org|coingecko.com|coinmarketcap.com|solscan.io|basescan.org|bscscan.com|etherscan.io|vercel.app|netlify.app|gitbook.io|substack.com|notion.site|zora.co|clanker.world|believe.app|letsbonk.fun|moonshot.money|raydium.io|jup.ag|uniswap.org|apple.com|amazon.com|kick.com|twitch.tv)$/i;
const hostOf = (u) => { try { const h = new URL(/^https?:/i.test(u) ? u : 'https://' + u).hostname.toLowerCase().replace(/^www./, ''); return GENERIC.test(h) ? null : h; } catch { return null; } };
const domains = fs.existsSync(DOUT) ? JSON.parse(fs.readFileSync(DOUT, 'utf8')) : {};
const CH = { SOL: 'solana', BASE: 'base', BNB: 'bsc', ETH: 'ethereum', HYPEREVM: 'hyperevm', MONAD: 'monad', INK: 'ink' };

const db = new DatabaseSync(path.join(__dirname, '..', 'telegram-bot', 'TelegramBot', 'fomofaster_ws.db'), { readOnly: true });
const rows = db.prepare('select Chain, Address from TokenAges').all().filter(r => CH[r.Chain]);
const index = fs.existsSync(OUT) ? JSON.parse(fs.readFileSync(OUT, 'utf8')) : {};
const CHECKED = path.join(DIR, 'checked.json');
const done = new Set(fs.existsSync(CHECKED) ? JSON.parse(fs.readFileSync(CHECKED, 'utf8')) : Object.values(index).flat().map(t => t.chain + ':' + t.address));

const profileHandle = (u) => {
  const m = /(?:x|twitter)\.com\/(?:#!\/)?([A-Za-z0-9_]{1,15})\/?(?:\?.*)?$/i.exec(String(u || '').trim());
  if (!m) return null;
  const h = m[1].toLowerCase();
  return ['i', 'home', 'search', 'intent', 'share', 'hashtag'].includes(h) ? null : h;
};

(async () => {
  const groups = {};
  for (const r of rows) (groups[CH[r.Chain]] ||= []).push(r.Address);
  let calls = 0, found = 0;
  for (const [chain, addrs] of Object.entries(groups)) {
    for (let i = 0; i < addrs.length; i += 30) {
      const batch = addrs.slice(i, i + 30).filter(a => !done.has(chain + ':' + a));
      if (!batch.length) continue;
      let pairs = [];
      for (let tries = 0; tries < 3; tries++) {
        try {
          const r = await fetch(`https://api.dexscreener.com/tokens/v1/${chain}/${batch.join(',')}`, { signal: AbortSignal.timeout(15000) });
          if (r.status === 429) { await new Promise(r => setTimeout(r, 20000)); continue; }
          pairs = await r.json(); break;
        } catch { await new Promise(r => setTimeout(r, 3000)); }
      }
      calls++;
      for (const a of batch) done.add(chain + ':' + a);
      const best = {};
      for (const p of Array.isArray(pairs) ? pairs : []) {
        const a = p.baseToken?.address; if (!a) continue;
        if (!best[a] || (p.liquidity?.usd || 0) > (best[a].liquidity?.usd || 0)) best[a] = p;
      }
      for (const p of Object.values(best)) {
        for (const w of p.info?.websites || []) { const h = hostOf(w.url); if (h) (domains[h] ||= []).push({ chain, address: p.baseToken.address, symbol: p.baseToken.symbol, liq: Math.round(p.liquidity?.usd || 0), mc: Math.round(p.marketCap || p.fdv || 0), created: p.pairCreatedAt || null }); }
        for (const s of p.info?.socials || []) {
          if (s.type !== 'twitter') continue;
          const h = profileHandle(s.url); if (!h) continue;
          (index[h] ||= []).push({ chain, address: p.baseToken.address, symbol: p.baseToken.symbol, liq: Math.round(p.liquidity?.usd || 0), mc: Math.round(p.marketCap || p.fdv || 0), created: p.pairCreatedAt || null });
          found++;
        }
      }
      if (calls % 50 === 0) { fs.writeFileSync(OUT, JSON.stringify(index)); fs.writeFileSync(DOUT, JSON.stringify(domains)); fs.writeFileSync(CHECKED, JSON.stringify([...done])); console.log(new Date().toISOString().slice(11, 19), chain, i, '/', addrs.length, 'handles', Object.keys(index).length, 'links', found, 'domains', Object.keys(domains).length); }
      await new Promise(r => setTimeout(r, 230));
    }
  }
  fs.writeFileSync(OUT, JSON.stringify(index)); fs.writeFileSync(DOUT, JSON.stringify(domains)); fs.writeFileSync(CHECKED, JSON.stringify([...done]));
  console.log('done handles', Object.keys(index).length, 'links', found, 'calls', calls);
})();
