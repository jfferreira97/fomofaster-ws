namespace TelegramBot.Models;

// X Major Interaction: a big X account interacting with an EXISTING project (posted / reposted / replied / quoted its CA or
// its account, linked its site, followed its account). Found by xmajor-sidecar, which posts each alert here with a copy of
// the post (CardJson) and later how high the coin went (PeakMc). Shown on the feed's own tab to users with the feature flag.
public class XMajorAlert
{
    public int Id { get; set; }
    public string Key { get; set; } = string.Empty;          // the sidecar's id for the alert (peaks refer to it)
    public DateTime At { get; set; }
    public string Who { get; set; } = string.Empty;          // the big account, lowercase, no @
    public int? WhoFollowers { get; set; }
    public string? Why { get; set; }                         // why the account counts as major
    public string How { get; set; } = string.Empty;          // follow, reply, quote, mention, website, ca-in-post...
    public string? Type { get; set; }                        // the post's type: TWEET, REPLY, QUOTE, RETWEET (null on a follow)
    public string? Act { get; set; }                         // icon + word for the kind of interaction ("🔁 repost")
    public string? Verb { get; set; }                        // "replied to", "linked the site of"...
    public string? Target { get; set; }                      // "@account" or a site
    public string Chain { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string? Symbol { get; set; }
    public string? Name { get; set; }
    public double Mc { get; set; }                           // market cap when the alert went out
    public double Liq { get; set; }
    public string? Link { get; set; }                        // how the post points at the coin, in one line
    public string? Checks { get; set; }                      // the alert's check lines (✅/❌ ...) joined with \n
    public string? Text { get; set; }
    public string? TweetId { get; set; }
    public string? SubHandle { get; set; }
    public string? SubId { get; set; }
    public string? Confluence { get; set; }                  // earlier major accounts on the same project, comma separated
    public string? CardJson { get; set; }                    // the post (or the followed profile) as X showed it
    public double? PeakMc { get; set; }
    public DateTime? PeakAt { get; set; }
    public DateTime? DeletedAt { get; set; }                 // the admin untracked the account: hidden for everyone
}

// A user muted something on their own X Major Interaction tab: an account (Kind "account", Address ""), a token from any
// account (Kind "token", Handle ""), or one token from one account (Kind "pair"). UserId 0 + token = removed for everyone.
public class XMajorDismissal
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Kind { get; set; } = "account";
    public string Handle { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public DateTime At { get; set; }
}
