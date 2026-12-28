using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Data;
using TelegramBot.Models;

namespace TelegramBot.Services;

// First setup (owner 2026-12-16): a user picks the trader groups they get alerts from, plus Trending, Locks and X Major
// Interactions, in Telegram (a menu under the welcome) or on the site (/manage shows the same choice until it is saved).
// Buys, sells, calls and theses all stay on; the choice is only whose. Saving REPLACES every follow the user had.
//   Users.SetupState: 0 = done; 1 = not done yet, alerts keep coming (users who were there before this existed);
//   2 = not done yet and nothing is sent (a brand-new user).
// Someone who never saves is not left without alerts (owner 2026-12-28): after StartsAfter their alerts start with whatever is on in
// the menu (SetupAutoStartService). A new user's free trial starts with their alerts, saved or not, never before. Someone who blocked
// the bot and comes back gets the settings they had, with no menu.
public static class SetupStates
{
    public const int Done = 0, Pending = 1, Held = 2;
}

// Alerts per hour over the last 7 days for each choice, so a user sees what a pick will cost them. Worked out every 30
// minutes from the alert log (Notifications, by the trader's group) and XMajorAlerts, never per message.
public class SetupRatesService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<SetupRatesService> _logger;
    private volatile IReadOnlyDictionary<string, double> _rates = new Dictionary<string, double>();

    public SetupRatesService(IServiceProvider services, ILogger<SetupRatesService> logger) { _services = services; _logger = logger; }

    public double PerHour(string id) => _rates.TryGetValue(id, out var v) ? v : 0;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // the last numbers are kept in AppConfigs, so a menu sent right after a restart doesn't say "rare" for everything
        try { await LoadSavedAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Setup rates: loading saved failed"); }
        try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { _rates = await ComputeAsync(ct); await SaveAsync(_rates, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Setup rates: computing failed"); }
            try { await Task.Delay(TimeSpan.FromMinutes(30), ct); } catch (OperationCanceledException) { return; }
        }
    }

    private const string SavedKey = "SetupRatesPerHour";

    private async Task LoadSavedAsync(CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var v = await db.AppConfigs.AsNoTracking().Where(c => c.Key == SavedKey).Select(c => c.Value).FirstOrDefaultAsync(ct);
        if (v != null && System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, double>>(v) is { Count: > 0 } d && _rates.Count == 0) _rates = d;
    }

    private async Task SaveAsync(IReadOnlyDictionary<string, double> rates, CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == SavedKey, ct);
        if (row == null) db.AppConfigs.Add(row = new AppConfig { Key = SavedKey, Description = "Last alerts-per-hour by setup choice (SetupRatesService)" });
        row.Value = System.Text.Json.JsonSerializer.Serialize(rates);
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private async Task<IReadOnlyDictionary<string, double>> ComputeAsync(CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
        const double hours = 7 * 24;
        var r = new Dictionary<string, double>();
        async Task Read(string sql, Func<string, string?> key)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 120;
            using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
                if (!rd.IsDBNull(0) && key(rd.GetString(0)) is { } k) r[k] = rd.GetInt64(1) / hours;
        }
        // counted per trader first (a plain GROUP BY), then summed by group here: a join on lower(handle) over a week of alerts took ~90 s
        var groupOf = (await db.Traders.AsNoTracking().Where(t => t.Category != null).Select(t => new { t.Handle, t.Platform, t.Category }).ToListAsync(ct))
            .GroupBy(t => (t.Handle.ToLowerInvariant(), t.Platform.ToString())).ToDictionary(g => g.Key, g => g.First().Category!);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT Trader, Platform, COUNT(*) FROM Notifications WHERE SentAt > datetime('now','-7 days') AND Type NOT LIKE 'CUSTOM%' AND Trader IS NOT NULL GROUP BY Trader, Platform";
            cmd.CommandTimeout = 120;
            using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
                if (groupOf.TryGetValue((rd.GetString(0).ToLowerInvariant(), rd.GetString(1)), out var cat))
                    r[cat] = (r.TryGetValue(cat, out var v) ? v : 0) + rd.GetInt64(2) / hours;
        }
        await Read(@"SELECT Type, COUNT(*) FROM Notifications WHERE SentAt > datetime('now','-7 days') AND Type IN ('CUSTOM_Trending','CUSTOM_Lock') GROUP BY Type",
            t => t == "CUSTOM_Trending" ? "trending" : "locks");
        await Read(@"SELECT 'xmajor', COUNT(*) FROM XMajorAlerts WHERE At > datetime('now','-7 days') AND DeletedAt IS NULL", t => t);
        _logger.LogInformation("Setup rates: {Rates}", string.Join(", ", r.Select(kv => $"{kv.Key} {kv.Value:0.#}/h")));
        return r;
    }
}

public class SetupService
{
    public static readonly TimeSpan StartsAfter = TimeSpan.FromMinutes(10);
    private static readonly SemaphoreSlim ApplyLock = new(1, 1);   // a Save and the automatic start never both run for the same user

    public static readonly string[] Groups = { TraderCategories.Holder, TraderCategories.Runner, TraderCategories.Flipper, TraderCategories.Hourly, TraderCategories.Scalper };
    public static readonly string[] Extras = { "trending", "locks", "xmajor" };
    // what comes switched on: multi-day holders, day holds and the three extras (owner 2026-12-16)
    public static readonly IReadOnlySet<string> Defaults = new HashSet<string> { TraderCategories.Holder, TraderCategories.Runner, "trending", "locks", "xmajor" };

    private static readonly Dictionary<string, string> ExtraLabels = new() { ["trending"] = "Trending", ["locks"] = "Locks", ["xmajor"] = "𝕏 Major Interactions" };
    private static readonly Dictionary<string, string> ExtraButton = new() { ["trending"] = "🔥 Trending", ["locks"] = "🔒 Locks", ["xmajor"] = "𝕏 Major Interactions" };
    // what the three extras are, selling them in a line each (never a speed claim, never where the data comes from)
    private static readonly Dictionary<string, string> ExtraDesc = new()
    {
        ["trending"] = "Our own algorithm: traders who, together, send coins up more often than not, all buying the same token within minutes.",
        ["locks"] = "A token's supply gets locked or burned.",
        ["xmajor"] = "A huge X account (big CEOs, founders, famous names) reposts, replies to or follows a coin's project. You see it as it happens, with the post.",
    };

    private readonly AppDbContext _db;
    private readonly ITraderService _traders;
    private readonly ActiveUserCache _activeUsers;
    private readonly SetupRatesService _rates;
    private readonly AppConfigService _config;
    private readonly ILogger<SetupService> _logger;

    public SetupService(AppDbContext db, ITraderService traders, ActiveUserCache activeUsers, SetupRatesService rates, AppConfigService config, ILogger<SetupService> logger)
    { _db = db; _traders = traders; _activeUsers = activeUsers; _rates = rates; _config = config; _logger = logger; }

    public static string Label(string id) => ExtraLabels.TryGetValue(id, out var l) ? l : TraderCategories.All.First(c => c.Id == id).Label;
    public static string Pretty(string id) => ExtraButton.TryGetValue(id, out var b) ? b : Label(id);
    public static string Desc(string id) => ExtraDesc.TryGetValue(id, out var d) ? d : TraderCategories.All.First(c => c.Id == id).Description;
    public double PerHour(string id) => _rates.PerHour(id);
    public double Total(IEnumerable<string> on) => on.Sum(_rates.PerHour);

    // spelled out, so anyone reads it: per hour while that is a small number, per minute once it is not
    public static string RateText(double perHour)
    {
        if (!(perHour > 0)) return "rare";
        if (perHour < 1) return "under 1 notification per hour";
        if (perHour < 60) { var h = Math.Round(perHour); return "~" + h.ToString(CultureInfo.InvariantCulture) + (h == 1 ? " notification per hour" : " notifications per hour"); }
        return "~" + Num(perHour / 60) + " notifications per minute";
    }

    // both ways, for the Save button: "~6 notifications per hour, ~0.1 per minute"
    public static string BothRates(double perHour)
    {
        if (!(perHour > 0)) return "rare";
        var h = perHour < 1 ? "under 1 notification per hour" : "~" + Math.Round(perHour).ToString(CultureInfo.InvariantCulture) + (Math.Round(perHour) == 1 ? " notification per hour" : " notifications per hour");
        var m = perHour / 60;
        return h + ", " + (m < 0.05 ? "under 0.1" : "~" + Num(m)) + " per minute";
    }
    private static string Num(double v) => v < 10 ? v.ToString("0.#", CultureInfo.InvariantCulture) : Math.Round(v).ToString(CultureInfo.InvariantCulture);

    // What the choice shows ticked: a finished setup shows what the user has; an unfinished one starts from the defaults, or
    // from what they had already switched on and off.
    public async Task<HashSet<string>> CurrentAsync(User u)
    {
        if (u.SetupState != SetupStates.Done) return FromDraft(u.SetupDraft) ?? new HashSet<string>(Defaults);
        var on = (await _db.UserCategoryFollows.AsNoTracking().Where(f => f.UserId == u.Id).Select(f => f.Category).ToListAsync())
            .Where(Groups.Contains).ToHashSet();
        if (u.NotifyTrending) on.Add("trending");
        if (u.NotifyLocks) on.Add("locks");
        if (u.NotifyXMajor) on.Add("xmajor");
        return on;
    }

    private static HashSet<string>? FromDraft(string? draft) =>
        draft?.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(x => Groups.Contains(x) || Extras.Contains(x)).ToHashSet();

    // Remembers what is switched on in a menu nobody saved yet, and gives them the full wait again from this tap.
    public Task SaveDraftAsync(long chatId, IReadOnlySet<string> on)
    {
        var draft = string.Join(",", on);
        var due = DateTime.UtcNow + StartsAfter;
        return _db.Users.Where(u => u.ChatId == chatId && u.SetupState == SetupStates.Held)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.SetupDraft, draft).SetProperty(u => u.SetupDueAt, due));
    }

    // The automatic start: what is on in the menu becomes their choice. Null when they saved in the meantime, or switched everything off.
    public async Task<HashSet<string>?> AutoStartAsync(int userId)
    {
        var user = await _db.Users.AsNoTracking().FirstAsync(u => u.Id == userId);
        var on = await CurrentAsync(user);
        if (on.Count == 0)
        {
            await _db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.SetupDueAt, (DateTime?)null));
            return null;
        }
        return await ApplyAsync(userId, on, onlyIfHeld: true) ? on : null;
    }

    // Saves a choice: the user's follows become exactly the picked groups (every trader in them, now and later), every
    // alert type from them on, the three extras as picked, auto-follow of new traders off, setup done.
    public async Task<bool> ApplyAsync(int userId, IReadOnlySet<string> on, bool onlyIfHeld = false)
    {
        await ApplyLock.WaitAsync();
        try { return await ApplyCoreAsync(userId, on, onlyIfHeld); }
        finally { ApplyLock.Release(); }
    }

    private async Task<bool> ApplyCoreAsync(int userId, IReadOnlySet<string> on, bool onlyIfHeld)
    {
        var user = await _db.Users.FirstAsync(u => u.Id == userId);
        await _db.Entry(user).ReloadAsync();   // the caller may have loaded it before waiting for the lock
        if (onlyIfHeld && user.SetupState != SetupStates.Held) return false;
        await _db.UserTraders.Where(ut => ut.UserId == userId).ExecuteDeleteAsync();
        await _db.UserCategoryFollows.Where(f => f.UserId == userId).ExecuteDeleteAsync();
        var now = DateTime.UtcNow;
        foreach (var g in Groups.Where(on.Contains))
            _db.UserCategoryFollows.Add(new UserCategoryFollow { UserId = userId, Category = g, FollowedAt = now });
        user.NotifyFomoBuySell = user.NotifyFomoThesis = user.NotifyPumpCallouts = user.NotifyPumpBuySell = true;
        user.NotifyTrending = on.Contains("trending");
        user.NotifyLocks = on.Contains("locks");
        user.NotifyXMajor = on.Contains("xmajor");
        user.AutoFollowFomoTraders = user.AutoFollowPumpTraders = false;
        if (WaitsForTrial(user)) user.TrialExpiresAt = now.AddHours(await _config.GetNewBotTrialHoursAsync());
        user.SetupState = SetupStates.Done;
        user.SetupDueAt = null;
        user.SetupDraft = null;
        await _db.SaveChangesAsync();
        await _traders.SyncCategoryFollowsAsync(userId);
        try { await _activeUsers.RefreshNowAsync(); } catch (Exception ex) { _logger.LogWarning(ex, "Active user cache refresh after setup failed"); }
        _logger.LogInformation("User {UserId} {How} setup: {Choice}", userId, onlyIfHeld ? "was started without finishing" : "finished", string.Join(", ", on));
        return true;
    }

    // One free trial per user, on the new bot, and only for someone without paid access.
    private static bool WaitsForTrial(User u) => u.SetupState == SetupStates.Held && u.IsOnNewBot && u.TrialExpiresAt == null
        && !(u.IsRN4L || (u.IsRegisteredNurse && u.RNExpiresAt > DateTime.UtcNow));

    // ---------- the Telegram menu ----------
    // One message for everyone it goes to (owner 2026-12-16: no separate texts for new, returning and existing users). The kind
    // letter in the buttons' data is kept only so old messages still parse.
    public string MenuText(char kind, User u, string siteLink)
    {
        var trial = u.TrialExpiresAt > DateTime.UtcNow && !(u.IsRN4L || (u.IsRegisteredNurse && u.RNExpiresAt > DateTime.UtcNow));
        var all = string.Join("\n\n", Groups.Concat(Extras).Select(g => $"*{Pretty(g)}* · {RateText(PerHour(g))}\n{Desc(g)}"));
        return "*GROUPCHAT: pick your alerts*\n\n"
             + "Live alerts when top FOMO and Pump.fun traders buy, sell, call or post a thesis:\n\n"
             + "👀 | MOONCAT at $85K MC 🟢 traderone bought $2,400\n\n"
             + (trial ? "Your free trial is on. " : WaitsForTrial(u) ? "Your free trial starts when your alerts do. " : "") + "Pick what you want:\n\n"
             + all
             + (u.SetupState == SetupStates.Held && u.SetupDueAt != null ? $"\n\nIf you don't save, what is 🟢 starts by itself in {StartsAfter.TotalMinutes:0} minutes." : "")
             + $"\n\nPrefer a bigger screen? [Set it up on the site]({siteLink})";
    }

    public InlineKeyboardMarkup MenuKeyboard(char kind, IReadOnlySet<string> on)
    {
        InlineKeyboardButton B(string id) => InlineKeyboardButton.WithCallbackData((on.Contains(id) ? "🟢 " : "🔴 ") + (ExtraButton.TryGetValue(id, out var s) ? s : Label(id)), $"ob:t:{id}:{kind}");
        var go = on.Count == 0 ? "Pick at least one" : "Save · " + BothRates(Total(on));
        return new InlineKeyboardMarkup(new[]
        {
            new[] { B(Groups[0]), B(Groups[1]) },
            new[] { B(Groups[2]), B(Groups[3]), B(Groups[4]) },
            new[] { B("trending"), B("locks") },
            new[] { B("xmajor") },
            new[] { InlineKeyboardButton.WithCallbackData(go, $"ob:go:{kind}") },
        });
    }

    // the ticks live on the message itself: read them back from its buttons
    public static HashSet<string> OnFromKeyboard(InlineKeyboardMarkup? kb)
    {
        var on = new HashSet<string>();
        foreach (var row in kb?.InlineKeyboard ?? Enumerable.Empty<IEnumerable<InlineKeyboardButton>>())
            foreach (var b in row)
                if (b.CallbackData is { } d && d.StartsWith("ob:t:", StringComparison.Ordinal) && (b.Text.StartsWith("🟢", StringComparison.Ordinal) || b.Text.StartsWith("✓ ", StringComparison.Ordinal)))
                    on.Add(d.Split(':')[2]);
        return on;
    }

    public static string DoneText(IReadOnlySet<string> on, User? u = null, bool byItself = false)
    {
        var g = Groups.Where(on.Contains).Select(Label).ToList();
        var x = Extras.Where(on.Contains).Select(Label).ToList();
        var who = g.Count > 0 ? "Alerts from: " + string.Join(", ", g) + "." : "No trader groups.";
        var also = x.Count > 0 ? " Also " + string.Join(", ", x) + "." : "";
        var lead = byItself ? "*Your alerts are on.* You hadn't saved a choice yet, so we started what was 🟢.\n\n" : "*You're set.* ";
        var trial = u?.TrialExpiresAt > DateTime.UtcNow && !(u.IsRN4L || (u.IsRegisteredNurse && u.RNExpiresAt > DateTime.UtcNow))
            ? $"\n\nYour free trial is on, everything unlocked until {u.TrialExpiresAt.Value.ToString("d MMM HH:mm", CultureInfo.InvariantCulture)} UTC." : "";
        return $"{lead}{who}{also}{trial}\n\nChange it any time in your settings.";
    }
}

// Starts the alerts of new users who opened the menu and never saved it, once their wait is over, and tells them.
public class SetupAutoStartService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly ITelegramService _telegram;
    private readonly ILogger<SetupAutoStartService> _logger;

    public SetupAutoStartService(IServiceProvider services, ITelegramService telegram, ILogger<SetupAutoStartService> logger)
    { _services = services; _telegram = telegram; _logger = logger; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { return; }
            try { await TickAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogError(ex, "Automatic setup start failed"); }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        List<(int Id, long ChatId)> due;
        using (var scope = _services.CreateScope())
        {
            var now = DateTime.UtcNow;
            due = (await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking()
                .Where(u => u.IsActive && u.SetupState == SetupStates.Held && u.SetupDueAt != null && u.SetupDueAt <= now)
                .Select(u => new { u.Id, u.ChatId }).ToListAsync(ct)).Select(u => (u.Id, u.ChatId)).ToList();
        }
        foreach (var (id, chatId) in due)
        {
            try
            {
                using var scope = _services.CreateScope();   // one each, so a failure never leaks into the next user
                var on = await scope.ServiceProvider.GetRequiredService<SetupService>().AutoStartAsync(id);
                if (on == null) continue;
                var user = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking().FirstAsync(u => u.Id == id, ct);
                await _telegram.SendPlainMessageAsync(chatId, SetupService.DoneText(on, user, byItself: true), markdown: true, buttonText: "Open my settings",
                    buttonUrl: await scope.ServiceProvider.GetRequiredService<WebSessionService>().ManageLinkAsync(chatId));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogError(ex, "Automatic setup start failed for user {UserId}", id); }
        }
    }
}
