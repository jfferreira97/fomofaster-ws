// node --env-file-if-exists=.env experiments/vipwatch/tg.cjs < message.txt   -> sends the text (plain, no HTML) to the owner's admin chat
let t = '';
process.stdin.on('data', c => t += c).on('end', async () => {
  t = t.trim().slice(0, 3900);
  if (!t) return;
  const r = await fetch(`https://api.telegram.org/bot${process.env.ADMIN_BOT_TOKEN}/sendMessage`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ chat_id: process.env.ALERT_CHAT_ID, text: t, disable_web_page_preview: true }) });
  console.log('telegram', r.status);
});
