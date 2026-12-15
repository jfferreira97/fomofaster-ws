// A copy of the post (or profile) behind an alert, taken when the alert goes out, so the feed can draw it the way X does
// without asking X again: author, text, pictures, the quoted post, counters. X's own GraphQL as a logged-out guest
// (rettiwt-api), no account involved. Returns null when X does not answer; the alert goes out anyway.
let rettiwt = null;
const client = () => {
  if (!rettiwt) { const { Rettiwt } = require('rettiwt-api'); rettiwt = new Rettiwt({ timeout: 10000 }); }
  return rettiwt;
};
const big = (u) => (u ? String(u).replace(/_normal(\.\w+)$/, '_200x200$1') : null);
const ms = (s) => { const t = Date.parse(s || ''); return Number.isFinite(t) ? t : null; };

function author(u) {
  const leg = u?._raw?.legacy || {};
  return {
    handle: u?.userName || leg.screen_name || '', name: u?.fullName || leg.name || '',
    avatar: big(u?.profileImage || leg.profile_image_url_https), verified: !!(u?.isVerified || u?._raw?.is_blue_verified),
    followers: u?.followersCount ?? leg.followers_count ?? null, joined: ms(u?.createdAt || leg.created_at),
  };
}
function media(t) {
  const list = t?._raw?.legacy?.extended_entities?.media || [];
  return list.slice(0, 4).map((m) => ({ type: m.type, src: m.media_url_https, w: m.original_info?.width || null, h: m.original_info?.height || null }));
}
function text(t) {
  let s = t?.fullText || '';
  // X shows the real link, not t.co, and drops the trailing link to the post's own picture
  for (const u of t?._raw?.legacy?.entities?.urls || []) if (u.url && u.expanded_url) s = s.split(u.url).join(u.expanded_url);
  for (const m of t?._raw?.legacy?.extended_entities?.media || []) if (m.url) s = s.split(m.url).join('');
  return s.trim();
}
function post(t) {
  return {
    id: t.id, url: t.url, author: author(t.tweetBy), at: ms(t.createdAt), text: text(t), media: media(t),
    replyTo: t._raw?.legacy?.in_reply_to_screen_name || null,
    quote: t.quoted ? { url: t.quoted.url, author: author(t.quoted.tweetBy), at: ms(t.quoted.createdAt), text: text(t.quoted), media: media(t.quoted) } : null,
    likes: t.likeCount ?? null, retweets: t.retweetCount ?? null, replies: t.replyCount ?? null, views: t.viewCount ?? null, bookmarks: t.bookmarkCount ?? null,
  };
}

// The post an alert is about. A repost is drawn as the original post, with who reposted it.
async function tweetCard(id) {
  try {
    const t = await client().tweet.details(String(id));
    if (!t) return null;
    if (t.retweetedTweet) return { ...post(t.retweetedTweet), repostedBy: author(t.tweetBy) };
    return post(t);
  } catch { return null; }
}

// The account an alert is about when there is no post (a follow): its X profile.
async function profileCard(handle) {
  try {
    const u = await client().user.details(String(handle).replace(/^@/, ''));
    if (!u) return null;
    const leg = u._raw?.legacy || {};
    let bio = u.description || leg.description || '';
    for (const x of leg.entities?.description?.urls || []) if (x.url && x.expanded_url) bio = bio.split(x.url).join(x.expanded_url);
    return {
      profile: true, ...author(u), banner: u.profileBanner || leg.profile_banner_url || null, bio,
      following: u.followingsCount ?? leg.friends_count ?? null, site: leg.entities?.url?.urls?.[0]?.expanded_url || null,
      url: 'https://x.com/' + (u.userName || handle),
    };
  } catch { return null; }
}

module.exports = { tweetCard, profileCard };
