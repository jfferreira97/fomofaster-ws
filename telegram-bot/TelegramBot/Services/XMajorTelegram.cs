using System.Net;
using System.Text.RegularExpressions;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Models;

namespace TelegramBot.Services;

// X Major Interaction alerts as they go to users in Telegram: the same layout xmajor-sidecar sends the owner (HTML), plus the three
// mute buttons. Callback data: xm:a|t|p:<alertId> mutes the account / the token / the token from that account, xm:u:<dismissalId>:<alertId>
// takes the mute back, xm:n is a label that does nothing.
public static class XMajorTelegram
{
    private static string Esc(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string Fol(int? n) => n is not int v ? "0" : v >= 1_000_000 ? (v / 1e6).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "M" : v >= 1000 ? Math.Round(v / 1e3).ToString(System.Globalization.CultureInfo.InvariantCulture) + "k" : v.ToString();
    private static string FmtK(double n) => n >= 1e6 ? "$" + (n / 1e6).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "M" : "$" + Math.Round(n / 1e3).ToString(System.Globalization.CultureInfo.InvariantCulture) + "k";
    private static string NoSource(string? s) => Regex.Replace(s ?? "", @"\s*\bAxiom\b", "", RegexOptions.IgnoreCase).Trim();   // the tracker behind the list is never named to users
    private static string Hidden(string ca) => ca.Length > 4 ? ca[..2] + new string('*', ca.Length - 4) + ca[^2..] : ca;

    public static string ChartUrl(XMajorAlert a) => $"https://dexscreener.com/{Uri.EscapeDataString(a.Chain)}/{Uri.EscapeDataString(a.Address)}";

    // Telegram turns a bare @name into a Telegram user link and $SYM into a search: every @name and the coin's $SYM goes in an explicit link.
    private static string Linked(string? text, XMajorAlert a)
    {
        var t = Esc(text);
        t = Regex.Replace(t, @"(^|[^\w/])@(\w{1,15})", m => $"{m.Groups[1].Value}<a href=\"https://x.com/{m.Groups[2].Value}\">@{m.Groups[2].Value}</a>");
        return Regex.Replace(t, @"(^|[^\w])\$([A-Za-z]\w{0,14})", m => string.Equals(m.Groups[2].Value, a.Symbol, StringComparison.OrdinalIgnoreCase)
            ? $"{m.Groups[1].Value}<a href=\"{ChartUrl(a)}\">${m.Groups[2].Value}</a>" : m.Groups[1].Value + m.Groups[2].Value.ToUpperInvariant());
    }

    private static string AccountLink(string handle) => $"<a href=\"https://x.com/{handle}\">@{handle}</a>";

    // full = the coin, contract, post and links (paid and trial users); otherwise the free version: the coin is "a coin", the contract is
    // masked, and the post and the target (which would give the coin away) stay out, like the other alerts.
    public static string Html(XMajorAlert a, bool full)
    {
        var why = NoSource(a.Why);
        var whyPart = why.Length > 0 && !string.Equals(why, "mega account", StringComparison.OrdinalIgnoreCase) ? " · " + Esc(why) : "";
        var head = $"𝕏 <b>X Major Interaction</b> · {Esc(a.Act)}\n";
        var who = $"{AccountLink(a.Who)} ({Fol(a.WhoFollowers)}{whyPart}) {Esc(a.Verb)} ";
        var market = $"mc {FmtK(a.Mc)} · liq {FmtK(a.Liq)}\n";
        if (!full)
            return head + who + $"<b>a coin</b> ({Esc(a.Chain)})\n" + market + $"<code>{Esc(Hidden(a.Address))}</code>\n\n{Esc(TelegramService.SubscribeFooter)}";

        var confluence = string.IsNullOrWhiteSpace(a.Confluence) ? ""
            : $"🔥 <b>2nd major account on this project</b> (after {string.Join(", ", a.Confluence.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(h => AccountLink(h.TrimStart('@'))))})\n";
        var target = string.IsNullOrWhiteSpace(a.Target) ? "" : Linked(a.Target, a) + " → ";
        var evidence = NoSource(a.Link);
        var body = (evidence.Length > 0 ? Linked(evidence, a) : "")
            + (string.IsNullOrWhiteSpace(a.Text) ? "" : $"\n<i>“{Linked(a.Text.Length > 160 ? a.Text[..160] : a.Text, a)}”</i>");
        return confluence + head + who + target + $"<b><a href=\"{ChartUrl(a)}\">${Esc(a.Symbol)}</a></b> ({Esc(a.Chain)})\n" + market
            + $"<code>{Esc(a.Address)}</code>\n\n" + (body.Length > 0 ? body + "\n\n" : "") + string.Join(" · ", Links(a));
    }

    // The account, the post, the original, the target, the chart: as the owner's copy links them.
    private static List<string> Links(XMajorAlert a)
    {
        var l = new List<string>();
        var kind = a.Type switch { "REPLY" => "reply", "QUOTE" => "quote", "RETWEET" => "repost", _ => "post" };
        if (!string.IsNullOrEmpty(a.TweetId)) l.Add($"<a href=\"https://x.com/{a.Who}/status/{Esc(a.TweetId)}\">{kind}</a>");
        if (!string.IsNullOrEmpty(a.SubId) && !string.IsNullOrEmpty(a.SubHandle)) l.Add($"<a href=\"https://x.com/{Esc(a.SubHandle)}/status/{Esc(a.SubId)}\">original</a>");
        if (a.Target is { Length: > 1 } t && t.StartsWith('@') && Regex.IsMatch(t[1..], @"^\w{1,15}$")) l.Add(AccountLink(t[1..]));
        else if (a.Target is { Length: > 0 } site && a.How == "website") l.Add($"<a href=\"https://{Esc(Regex.Replace(site, "^https?://", ""))}\">site</a>");
        l.Add($"<a href=\"{ChartUrl(a)}\">chart</a>");
        return l;
    }

    private static string Sym(XMajorAlert a) => "$" + (string.IsNullOrWhiteSpace(a.Symbol) ? "coin" : a.Symbol);

    // Three buttons for the full alert (free users can only mute the account: the coin is hidden from them).
    public static InlineKeyboardMarkup Buttons(XMajorAlert a, bool full)
    {
        var account = InlineKeyboardButton.WithCallbackData($"🔇 @{a.Who}", $"xm:a:{a.Id}");
        if (!full) return new InlineKeyboardMarkup(new[] { new[] { account } });
        return new InlineKeyboardMarkup(new[]
        {
            new[] { account, InlineKeyboardButton.WithCallbackData($"🔇 {Sym(a)}", $"xm:t:{a.Id}") },
            new[] { InlineKeyboardButton.WithCallbackData($"🔇 {Sym(a)} from @{a.Who}", $"xm:p:{a.Id}") },
        });
    }

    // After a tap: what was muted, and the way back.
    public static InlineKeyboardMarkup MutedButtons(XMajorAlert a, string what, int dismissalId) => new(new[]
    {
        new[] { InlineKeyboardButton.WithCallbackData("✅ Muted " + what, "xm:n"), InlineKeyboardButton.WithCallbackData("↩ Undo", $"xm:u:{dismissalId}:{a.Id}") },
    });

    // (kind, handle, address) of a mute under the storage convention: account -> address "", token -> handle "".
    public static (string Kind, string Handle, string Address, string Label) MuteOf(XMajorAlert a, char which)
    {
        var addr = NormalizeAddress(a.Address);
        return which switch
        {
            'a' => ("account", a.Who, "", "@" + a.Who),
            't' => ("token", "", addr, Sym(a)),
            _ => ("pair", a.Who, addr, $"{Sym(a)} from @{a.Who}"),
        };
    }

    // EVM addresses are stored lower-cased by the mute endpoints; Solana ones keep their case.
    public static string NormalizeAddress(string a) => a.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? a.ToLowerInvariant() : a;
}
