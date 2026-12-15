// node --env-file-if-exists=.env backfill.cjs [days=7]
// Sends the alerts of the last <days> days (data/signals.jsonl, alert:true) to the backend, with a copy of the post taken now and
// the peak seen since (data/vip-cases.jsonl), so the feed tab has the history from before it existed. Accounts untracked by hand are
// left out. Safe to run again: the backend keeps one row per key.
const fs = require('fs'), path = require('path');
const X = require('./xcard.cjs');
const DIR = path.join(__dirname, 'data');
const BACKEND = process.env.BACKEND_URL || 'http://127.0.0.1:8000';
const days = +process.argv[2] || 7, since = Date.now() - days * 864e5;
const VERB = { follow: 'followed', reply: 'replied to', quote: 'quoted', mention: 'mentioned', link: 'linked', website: 'linked the site of', 'ca-in-post': 'posted the CA of', 'reply-ca': 'replied with the CA of', 'quote-ca': 'quoted a post with the CA of', retweet: 'reposted', 'retweet-ca': 'reposted a post with the CA of' };
const ACT = (s) => s.how === 'follow' ? '➕ follow' : ({ RETWEET: '🔁 repost', REPLY: '💬 reply', QUOTE: '🗨️ quote' })[s.type] || '📝 post';
const lines = (f) => { try { return fs.readFileSync(path.join(DIR, f), 'utf8').split(/\r?\n/).filter(Boolean).map((l) => { try { return JSON.parse(l); } catch { return null; } }).filter(Boolean); } catch { return []; } };

(async () => {
  const gone = new Set(lines('untracked.jsonl').map((u) => String(u.handle || u.who || '').toLowerCase()));
  const peaks = new Map();
  for (const c of lines('vip-cases.jsonl')) { const k = c.who + '|' + c.address; peaks.set(k, Math.max(peaks.get(k) || 0, c.peakMc || 0)); }
  const seen = new Set(); let sent = 0, skipped = 0;
  for (const s of lines('signals.jsonl')) {
    if (!s.alert || s.at < since || gone.has(String(s.who).toLowerCase())) continue;
    const k = s.who + '|' + s.address + '|' + s.how; if (seen.has(k)) { skipped++; continue; } seen.add(k);
    let card = s.tweetId ? await X.tweetCard(s.tweetId) : null;
    if (!card && s.subId) card = await X.tweetCard(s.subId);
    if (!card && s.target && String(s.target).startsWith('@')) card = await X.profileCard(s.target);
    const body = {
      key: 'bf' + s.at.toString(36) + String(s.who).slice(0, 8), at: new Date(s.at).toISOString(), who: s.who, whoFollowers: s.followers ?? null,
      why: s.vip ? String(s.vip).replace(/\s*Axiom\b/g, '') : null, how: s.how, type: s.type || null, act: ACT(s), verb: VERB[s.how] || s.how,
      target: s.target || null, chain: s.chain, address: s.address, symbol: s.symbol, name: s.name || null, mc: s.start?.mc ?? null, liq: s.start?.liq ?? null,
      link: s.evidence?.length ? String(s.evidence[0]).replace(/^🔎 LINK: /, '') : (s.why || null), text: s.text || null,
      checks: (s.evidence || []).slice(1),
      tweetId: s.tweetId || null, subHandle: s.subHandle || null, subId: s.subId || null, confluence: s.confluence || null, card,
    };
    const r = await fetch(BACKEND + '/api/internal/xmajor/alert', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    const peak = peaks.get(s.who + '|' + s.address);
    if (r.ok && peak && peak > (body.mc || 0)) await fetch(BACKEND + '/api/internal/xmajor/peak', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ key: body.key, peakMc: peak, at: new Date().toISOString() }) });
    console.log(r.status, s.who, s.symbol, card ? 'card' : 'no card');
    sent++;
  }
  console.log('sent', sent, 'dup skipped', skipped);
})();
