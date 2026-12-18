using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;
using TelegramBot.Data;
using TelegramBot.Models;

namespace TelegramBot.Services;

public class TraderService : ITraderService
{
    private readonly AppDbContext _dbContext;
    private readonly ILogger<TraderService> _logger;
    private readonly TelegramBotClient? _botClient;
    private readonly TelegramBotClient? _deprecatedBotClient;
    private readonly IServiceProvider _serviceProvider;

    // Same relaunch banner as TelegramService — kept in sync manually since this is the
    // other place that messages users directly rather than through it (new-trader
    // broadcast uses Markdown links the plain-text ITelegramService send doesn't support).
    private const string DeprecationBanner =
        "🚨 THIS BOT IS BEING DEPRECATED. MOVE TO @GROUPCHAT\\_ALERTS\\_BOT 🚨\n" +
        "Just /start it — your whole setup (followed traders, settings, subscription) carries over automatically. Nothing is lost, nothing is destructive. Once you've switched, you can mute or block this old bot.";

    public TraderService(
        AppDbContext dbContext,
        ILogger<TraderService> logger,
        IOptions<TelegramSettings> settings,
        IServiceProvider serviceProvider)
    {
        _dbContext = dbContext;
        _logger = logger;
        _serviceProvider = serviceProvider;

        if (!string.IsNullOrEmpty(settings.Value.BotToken))
        {
            _botClient = new TelegramBotClient(settings.Value.BotToken);
        }
        if (!string.IsNullOrEmpty(settings.Value.DeprecatedBotToken))
        {
            _deprecatedBotClient = new TelegramBotClient(settings.Value.DeprecatedBotToken);
        }
    }

    private (TelegramBotClient? client, string message) ResolveForUser(bool isOnNewBot, string message)
    {
        if (isOnNewBot || _deprecatedBotClient == null)
            return (_botClient, message);

        return (_deprecatedBotClient, $"{DeprecationBanner}\n\n{message}");
    }

    public async Task<Trader?> GetTraderByHandleIgnoreCaseAsync(string handle, Platform platform = Platform.Fomo)
    {
        // Sees traders the study holds too (see Trader.Study): a live event must never create a second row for one, and a user adding or
        // following one by handle takes it out of the study (FollowTraderAsync).
        return await _dbContext.Traders.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Handle.ToLower() == handle.ToLower() && t.Platform == platform);
    }

    public async Task<Trader?> GetTraderByIdAsync(int traderId)
    {
        return await _dbContext.Traders.FindAsync(traderId);
    }

    public async Task<List<Trader>> GetAllTradersAsync()
    {
        return await _dbContext.Traders.OrderBy(t => t.Id).ToListAsync();
    }

    public async Task<List<Trader>> GetTradersByUserIdAsync(int userId)
    {
        return await _dbContext.UserTraders
            .Where(ut => ut.UserId == userId)
            .Include(ut => ut.Trader)
            .Select(ut => ut.Trader)
            .OrderBy(t => t.Id)
            .ToListAsync();
    }

    public async Task<Trader> AddOrUpdateTraderAsync(string handle, Platform platform = Platform.Fomo)
    {
        var trader = await GetTraderByHandleIgnoreCaseAsync(handle, platform);
        var isNewTrader = trader == null;

        if (trader == null)
        {
            trader = new Trader
            {
                Handle = handle,
                Platform = platform,
                FirstSeenAt = DateTime.UtcNow,
                LastSeenAt = DateTime.UtcNow,
            };

            _dbContext.Traders.Add(trader);
            _logger.LogInformation("New trader added: Handle={Handle} Platform={Platform}", handle, platform);
        }
        else
        {
            if (trader.Handle != handle)
            {
                _logger.LogInformation("Trader handle casing updated: {OldHandle} => {NewHandle}", trader.Handle, handle);
                trader.Handle = handle;
            }
            trader.LastSeenAt = DateTime.UtcNow;
            _logger.LogInformation("Trader updated: Handle={Handle}", handle);
        }

        await _dbContext.SaveChangesAsync();

        if (isNewTrader)
        {
            // Runs before the broadcast so the announcement can tell requesters they're
            // already following, rather than pointing them at /follow for a trader they asked for.
            var requesterIds = await FollowSuggestionRequestersAsync(trader);

            if (_botClient != null)
            {
                await BroadcastNewTraderMessageAsync(trader, requesterIds);
            }
        }

        return trader;
    }

    // A trader a user added on /manage, once our own account on that platform follows them: created now (no waiting for their
    // first trade), everyone who asked for them followed, and the new-trader announcement sent in the background so the page
    // does not wait on a Telegram send per active user. If their first trade created them in the meantime, that row is used.
    public async Task<Trader> RegisterAddedTraderAsync(string handle, Platform platform)
    {
        var trader = await GetTraderByHandleIgnoreCaseAsync(handle, platform);
        if (trader != null)
        {
            await FollowSuggestionRequestersAsync(trader);
            return trader;
        }

        trader = new Trader { Handle = handle, Platform = platform, FirstSeenAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow };
        _dbContext.Traders.Add(trader);
        try
        {
            await _dbContext.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // created a moment ago by their first trade (unique handle per platform): use that one
            _dbContext.Entry(trader).State = EntityState.Detached;
            var existing = await GetTraderByHandleIgnoreCaseAsync(handle, platform)
                ?? throw new InvalidOperationException($"trader {handle} ({platform}) could not be created");
            await FollowSuggestionRequestersAsync(existing);
            return existing;
        }
        _logger.LogInformation("New trader added from /manage: Handle={Handle} Platform={Platform}", handle, platform);

        var requesterIds = await FollowSuggestionRequestersAsync(trader);
        if (_botClient != null)
        {
            var traderId = trader.Id;
            var scopes = _serviceProvider.GetRequiredService<IServiceScopeFactory>();
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var svc = (TraderService)scope.ServiceProvider.GetRequiredService<ITraderService>();
                    var created = await svc.GetTraderByIdAsync(traderId);
                    if (created != null) await svc.BroadcastNewTraderMessageAsync(created, requesterIds);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "New-trader announcement failed for trader {TraderId}", traderId);
                }
            });
        }
        return trader;
    }

    // A /manage suggestion is a standing request for one specific trader, which is a stronger
    // signal than a blanket auto-follow preference — so whoever asked gets followed the moment
    // the trader lands, whatever their settings say. FollowTraderAsync rather than
    // TryAutoFollowTraderAsync for the same reason: this is an explicit choice, so it should
    // clear a prior explicit unfollow too. Suggestion rows are left in place; they're the
    // per-user rate limit and the audit trail.
    private async Task<HashSet<int>> FollowSuggestionRequestersAsync(Trader trader)
    {
        var handle = trader.Handle.ToLower();
        var requesterIds = await _dbContext.SuggestedTraders
            .Where(s => s.Handle.ToLower() == handle && s.Platform == trader.Platform)
            .Select(s => s.UserId)
            .Distinct()
            .ToListAsync();

        foreach (var userId in requesterIds)
        {
            await FollowTraderAsync(userId, trader.Id);
        }

        if (requesterIds.Count > 0)
        {
            _logger.LogInformation(
                "Followed {Count} requester(s) onto suggested trader {Handle} ({Platform}), bypassing auto-follow settings",
                requesterIds.Count, trader.Handle, trader.Platform);
        }

        return requesterIds.ToHashSet();
    }

    // Silent upsert counterpart to AddOrUpdateTraderAsync — no broadcast, no "just
    // discovered live" framing. For seeding/re-syncing known-external trader rosters
    // (e.g. a platform's own trader leaderboard) where per-handle announcements to
    // every active user would be pure noise. Handles already on file are left alone;
    // `updated` is kept in the result shape for callers but is always 0 now.
    public async Task<BulkRegisterResult> BulkRegisterTradersAsync(IEnumerable<TraderSeedEntry> traders, Platform platform)
    {
        int added = 0, updated = 0;
        var newTraders = new List<Trader>();
        foreach (var entry in traders)
        {
            if (string.IsNullOrWhiteSpace(entry.Handle)) continue;

            var existing = await GetTraderByHandleIgnoreCaseAsync(entry.Handle, platform);
            if (existing == null)
            {
                var created = new Trader
                {
                    Handle = entry.Handle,
                    Platform = platform,
                    FirstSeenAt = DateTime.UtcNow,
                    LastSeenAt = DateTime.UtcNow,
                };
                _dbContext.Traders.Add(created);
                newTraders.Add(created);
                added++;
            }
        }

        await _dbContext.SaveChangesAsync();

        // Still silent, but a suggestion is a promise the manage page already made to the
        // requester — it shouldn't go unkept just because the roster sync found the trader
        // first instead of the live feed.
        foreach (var created in newTraders)
        {
            await FollowSuggestionRequestersAsync(created);
        }

        _logger.LogInformation("Bulk-registered {Added} new / updated {Updated} existing {Platform} traders (silent, no broadcast)", added, updated, platform);
        return new BulkRegisterResult(added, updated);
    }

    internal async Task BroadcastNewTraderMessageAsync(Trader trader, HashSet<int> requesterIds)
    {
        if (_botClient == null)
            return;

        var activeUsers = await _dbContext.Users
            .Where(u => u.IsActive)
            .ToListAsync();

        _logger.LogInformation("Broadcasting new trader {Handle} to {Count} active users", trader.Handle, activeUsers.Count);

        // New traders start out Unrated, so whoever follows that category already gets them.
        var followsUnrated = (await _dbContext.UserCategoryFollows
            .Where(f => f.Category == TraderCategories.Unrated)
            .Select(f => f.UserId)
            .ToListAsync()).ToHashSet();

        foreach (var user in activeUsers)
        {
            try
            {
                string message;
                var escapedHandle = trader.Handle.Replace("_", "\\_");
                var platformLabel = trader.Platform == Platform.Pump ? "PUMP.FUN" : "FOMO APP";
                var profileLink = trader.Platform == Platform.Pump
                    ? $"https://pump.fun/profile/{trader.Handle}"
                    : $"https://fomo.family/profile/{trader.Handle}";

                var autoFollowForPlatform = trader.Platform == Platform.Pump
                    ? user.AutoFollowPumpTraders
                    : user.AutoFollowFomoTraders;

                // Checked first: the follow already happened in FollowSuggestionRequestersAsync
                // and it outranks auto-follow OFF, so neither of the branches below describes
                // this user's actual state.
                if (requesterIds.Contains(user.Id))
                {
                    message = $@"🔔 A new sharp {platformLabel} trader, [{escapedHandle}]({profileLink}), was just added to our services!

✅ You added this trader, so you're following them — regardless of your auto-follow setting.

Use /unfollow {escapedHandle} or /unfollow {trader.Id} if you've changed your mind.
Use /settings to manage auto-follow and notification preferences.";
                }
                else if (followsUnrated.Contains(user.Id) && !autoFollowForPlatform)
                {
                    message = $@"🔔 A new sharp {platformLabel} trader, [{escapedHandle}]({profileLink}), was just added to our services!

✅ You'll get their alerts: you follow the 🆕 Unrated category, where new traders start until they've built a track record.

Use /unfollow {escapedHandle} or /unfollow {trader.Id} to mute them.";
                }
                else if (autoFollowForPlatform)
                {
                    await TryAutoFollowTraderAsync(user.Id, trader.Id);

                    message = $@"🔔 A new sharp {platformLabel} trader, [{escapedHandle}]({profileLink}), was just added to our services!

✅ This trader's trades will be tracked by you since you have {platformLabel} auto-follow ON.

Use /unfollow {escapedHandle} or /unfollow {trader.Id} if you do not desire this trader.
Use /settings to manage auto-follow and notification preferences.";
                }
                else
                {
                    message = $@"🔔 A new sharp {platformLabel} trader, [{escapedHandle}]({profileLink}), was just added to our services!

⚠️ You are NOT following this trader since you have {platformLabel} auto-follow OFF.

Use /follow {escapedHandle} or /follow {trader.Id} if you want to follow them.
Use /settings to manage auto-follow and notification preferences.";
                }

                var (targetClient, finalMessage) = ResolveForUser(user.IsOnNewBot, message);
                if (targetClient == null) continue;

                await targetClient.SendTextMessageAsync(
                    chatId: user.ChatId,
                    text: finalMessage,
                    parseMode: ParseMode.Markdown,
                    disableWebPagePreview: true
                );

                _logger.LogInformation("Sent new trader notification to user {ChatId}", user.ChatId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send new trader notification to user {ChatId}", user.ChatId);
            }
        }
    }

    // Explicit follow: the user (via /follow, the API, or the manage page) directly chose
    // this trader, so it always follows and always clears any prior exclusion — an explicit
    // action overrides a past explicit unfollow by design.
    public async Task<bool> FollowTraderAsync(int userId, int traderId)
    {
        await LeaveStudyAsync(traderId, userId);

        var existing = await _dbContext.UserTraders
            .FirstOrDefaultAsync(ut => ut.UserId == userId && ut.TraderId == traderId);

        await RemoveExclusionAsync(userId, traderId);

        if (existing != null)
        {
            existing.ViaCategory = null;   // theirs now: unfollowing the category won't take it
            await _dbContext.SaveChangesAsync();
            return false;
        }

        var userTrader = new UserTrader
        {
            UserId = userId,
            TraderId = traderId,
            FollowedAt = DateTime.UtcNow
        };

        _dbContext.UserTraders.Add(userTrader);
        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("User {UserId} now following trader {TraderId}", userId, traderId);
        return true;
    }

    // A user following a trader the study holds (in study, or dismissed by it) is a user adding them: they leave the study for good and
    // become an ordinary trader, announced like any new one. A dismissed one was unfollowed by our pump.fun account, which follows them again.
    private async Task LeaveStudyAsync(int traderId, int userId)
    {
        var t = await _dbContext.Traders.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == traderId);
        if (t == null || t.Study is not (TraderStudyStates.Study or TraderStudyStates.Dismissed)) return;
        var was = t.Study;
        t.Study = TraderStudyStates.User;
        t.StudyEndedAt = DateTime.UtcNow;
        var note = $"{t.StudyNote} | {was} -> added by user {userId} {DateTime.UtcNow:yyyy-MM-dd HH:mm}";
        t.StudyNote = note.Length > 1000 ? note[^1000..] : note;
        await _dbContext.SaveChangesAsync();
        TraderStudyRoster.Remove(t.Platform, t.Handle);
        _logger.LogInformation("Trader study: {Handle} ({Platform}) leaves the study ({Was}): user {UserId} follows them", t.Handle, t.Platform, was, userId);

        var (handle, platform, id) = (t.Handle, t.Platform, t.Id);
        var refollow = was == TraderStudyStates.Dismissed;
        var scopes = _serviceProvider.GetRequiredService<IServiceScopeFactory>();
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopes.CreateScope();
                if (refollow) await scope.ServiceProvider.GetRequiredService<SidecarFollowClient>().FollowAsync(platform, handle, CancellationToken.None);
                var svc = (TraderService)scope.ServiceProvider.GetRequiredService<ITraderService>();
                var trader = await svc.GetTraderByIdAsync(id);
                if (trader != null) await svc.BroadcastNewTraderMessageAsync(trader, new HashSet<int> { userId });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "New-trader announcement failed for trader {TraderId} (left the study)", id);
            }
        });
    }

    public async Task<bool> FollowTraderByHandleAsync(int userId, string handle, Platform platform = Platform.Fomo)
    {
        var trader = await GetTraderByHandleIgnoreCaseAsync(handle, platform);
        if (trader == null)
            return false;

        return await FollowTraderAsync(userId, trader.Id);
    }

    public async Task<bool> TryAutoFollowTraderAsync(int userId, int traderId)
    {
        var isExcluded = await _dbContext.TraderFollowExclusions
            .AnyAsync(e => e.UserId == userId && e.TraderId == traderId);

        if (isExcluded)
        {
            _logger.LogInformation("Skipping autofollow of trader {TraderId} for user {UserId}: previously unfollowed explicitly", traderId, userId);
            return false;
        }

        return await FollowTraderAsync(userId, traderId);
    }

    public async Task<bool> UnfollowTraderAsync(int userId, int traderId)
    {
        var userTrader = await _dbContext.UserTraders
            .FirstOrDefaultAsync(ut => ut.UserId == userId && ut.TraderId == traderId);

        if (userTrader == null)
            return false;

        _dbContext.UserTraders.Remove(userTrader);

        // Mark this pair as explicitly opted out, so no autofollow-driven path (new-trader
        // broadcast, follow-all, a followed category) silently re-adds it later.
        await AddExclusionAsync(userId, traderId);

        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("User {UserId} unfollowed trader {TraderId}", userId, traderId);
        return true;
    }

    // An exclusion only mutes a trader for a category the user followed BEFORE it was made. Plenty
    // of users carry hundreds of old exclusions from unfollow-all or pruning their list long before
    // categories existed; letting those silently gut a category they just followed would make
    // following one pointless. Unfollowing a trader after following their category always counts.
    public static bool IsMutedForCategory(DateTime? excludedAt, DateTime categoryFollowedAt) =>
        excludedAt is DateTime at && at >= categoryFollowedAt;

    private async Task AddExclusionAsync(int userId, int traderId)
    {
        var existing = await _dbContext.TraderFollowExclusions
            .FirstOrDefaultAsync(e => e.UserId == userId && e.TraderId == traderId);
        if (existing != null)
        {
            // Re-stamped so it also counts as a mute against categories followed since.
            existing.ExcludedAt = DateTime.UtcNow;
            return;
        }

        _dbContext.TraderFollowExclusions.Add(new TraderFollowExclusion
        {
            UserId = userId,
            TraderId = traderId,
            ExcludedAt = DateTime.UtcNow
        });
    }

    private async Task RemoveExclusionAsync(int userId, int traderId)
    {
        var existing = await _dbContext.TraderFollowExclusions
            .FirstOrDefaultAsync(e => e.UserId == userId && e.TraderId == traderId);
        if (existing != null)
            _dbContext.TraderFollowExclusions.Remove(existing);
    }

    public async Task<bool> UnfollowTraderByHandleAsync(int userId, string handle, Platform platform = Platform.Fomo)
    {
        var trader = await GetTraderByHandleIgnoreCaseAsync(handle, platform);
        if (trader == null)
            return false;

        return await UnfollowTraderAsync(userId, trader.Id);
    }

    public async Task<bool> IsFollowingAsync(int userId, int traderId)
    {
        return await _dbContext.UserTraders
            .AnyAsync(ut => ut.UserId == userId && ut.TraderId == traderId);
    }

    public async Task<List<int>> GetFollowerUserIdsForTraderAsync(int traderId)
    {
        return await _dbContext.UserTraders
            .Where(ut => ut.TraderId == traderId)
            .Select(ut => ut.UserId)
            .ToListAsync();
    }

    public async Task<List<int>> GetFollowerUserIdsForTraderHandleAsync(string handle, Platform platform = Platform.Fomo)
    {
        var trader = await GetTraderByHandleIgnoreCaseAsync(handle, platform);
        if (trader == null)
            return new List<int>();

        return await GetFollowerUserIdsForTraderAsync(trader.Id);
    }

    public async Task<Dictionary<int, FollowerFloors>> GetFollowerThresholdsForTraderHandleAsync(string handle, Platform platform = Platform.Fomo)
    {
        var trader = await GetTraderByHandleIgnoreCaseAsync(handle, platform);
        if (trader == null)
            return new Dictionary<int, FollowerFloors>();

        // Category follows are materialized as UserTrader rows (SyncCategoryFollowsAsync), so
        // this is the whole audience.
        return await _dbContext.UserTraders
            .Where(ut => ut.TraderId == trader.Id)
            .ToDictionaryAsync(ut => ut.UserId, ut => new FollowerFloors(ut.MinValueUsd, ut.MinMarketCap));
    }

    public async Task<bool> SetThresholdAsync(int userId, int traderId, decimal? minValueUsd)
    {
        var userTrader = await _dbContext.UserTraders
            .FirstOrDefaultAsync(ut => ut.UserId == userId && ut.TraderId == traderId);

        if (userTrader == null)
            return false;

        userTrader.MinValueUsd = minValueUsd;
        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("User {UserId} set MinValueUsd={MinValueUsd} for trader {TraderId}", userId, minValueUsd, traderId);
        return true;
    }

    public async Task<bool> SetMinMarketCapAsync(int userId, int traderId, decimal? minMarketCap)
    {
        var userTrader = await _dbContext.UserTraders
            .FirstOrDefaultAsync(ut => ut.UserId == userId && ut.TraderId == traderId);

        if (userTrader == null)
            return false;

        userTrader.MinMarketCap = minMarketCap;
        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("User {UserId} set MinMarketCap={MinMarketCap} for trader {TraderId}", userId, minMarketCap, traderId);
        return true;
    }

    public async Task<List<TraderBrowseEntry>> GetBrowseListAsync(int userId, Platform? platform)
    {
        var tradersQuery = _dbContext.Traders.AsQueryable();
        if (platform.HasValue)
            tradersQuery = tradersQuery.Where(t => t.Platform == platform.Value);

        var traders = await tradersQuery.OrderBy(t => t.Handle).ToListAsync();

        var follows = await _dbContext.UserTraders
            .Where(ut => ut.UserId == userId)
            .ToDictionaryAsync(ut => ut.TraderId, ut => new { ut.MinValueUsd, ut.ViaCategory, ut.MinMarketCap });
        var excludedAt = await _dbContext.TraderFollowExclusions
            .Where(e => e.UserId == userId)
            .ToDictionaryAsync(e => e.TraderId, e => e.ExcludedAt);
        var categoryFollowedAt = await _dbContext.UserCategoryFollows
            .Where(f => f.UserId == userId)
            .ToDictionaryAsync(f => f.Category, f => f.FollowedAt);
        bool IsMuted(Trader t) =>
            categoryFollowedAt.TryGetValue(TraderCategories.Effective(t.Category), out var since)
            && IsMutedForCategory(excludedAt.TryGetValue(t.Id, out var at) ? at : null, since);

        return traders.Select(t => new TraderBrowseEntry(
            t.Id,
            t.Handle,
            t.Platform,
            IsFollowing: follows.ContainsKey(t.Id),
            MinValueUsd: follows.GetValueOrDefault(t.Id)?.MinValueUsd,
            Category: TraderCategories.Effective(t.Category),
            IsMuted: !follows.ContainsKey(t.Id) && IsMuted(t),
            ViaCategory: follows.GetValueOrDefault(t.Id)?.ViaCategory,
            MinMarketCap: follows.GetValueOrDefault(t.Id)?.MinMarketCap
        )).ToList();
    }

    public async Task<int> FollowAllTradersAsync(int userId, bool enableAutoFollow = true)
    {
        var allTraders = await GetAllTradersAsync();
        var followedCount = 0;

        foreach (var trader in allTraders)
        {
            // The user explicitly asked to follow all, so this is an explicit action like
            // FollowTraderAsync, not the auto-follow path — it must clear prior exclusions
            // rather than honor them, or an unfollow-all before it permanently zeroes out
            // every future follow-all (exclusions never expire and TryAutoFollowTraderAsync
            // skips anything excluded).
            var success = await FollowTraderAsync(userId, trader.Id);
            if (success)
                followedCount++;
        }

        var user = await _dbContext.Users.FindAsync(userId);
        if (user != null && enableAutoFollow)
        {
            user.AutoFollowFomoTraders = true;
            user.AutoFollowPumpTraders = true;
            await _dbContext.SaveChangesAsync();
        }

        _logger.LogInformation("User {UserId} followed {Count} traders (all)", userId, followedCount);
        return followedCount;
    }

    public async Task<IReadOnlyList<string>> FollowStarterCategoriesAsync(int userId)
    {
        if (await _dbContext.UserTraders.AnyAsync(ut => ut.UserId == userId)
            || await _dbContext.UserCategoryFollows.AnyAsync(f => f.UserId == userId))
            return Array.Empty<string>();

        var now = DateTime.UtcNow;
        foreach (var category in TraderCategories.Starter)
            _dbContext.UserCategoryFollows.Add(new UserCategoryFollow { UserId = userId, Category = category, FollowedAt = now });
        await _dbContext.SaveChangesAsync();

        await SyncCategoryFollowsAsync(userId);

        _logger.LogInformation("User {UserId} started on categories {Categories}", userId, string.Join(", ", TraderCategories.Starter));
        return TraderCategories.Starter;
    }

    public async Task<int> SyncCategoryFollowsAsync(int? userId = null)
    {
        var catFollows = await _dbContext.UserCategoryFollows
            .Where(f => userId == null || f.UserId == userId)
            .ToListAsync();
        if (catFollows.Count == 0)
            return 0;

        var categories = catFollows.Select(f => f.Category).ToHashSet();
        var members = await _dbContext.Traders
            .Where(t => t.Category != null && categories.Contains(t.Category))
            .Select(t => new { t.Id, t.Category })
            .ToListAsync();
        var userIds = catFollows.Select(f => f.UserId).ToHashSet();
        var followed = (await _dbContext.UserTraders
            .Where(ut => userIds.Contains(ut.UserId))
            .Select(ut => new { ut.UserId, ut.TraderId })
            .ToListAsync()).Select(x => (x.UserId, x.TraderId)).ToHashSet();
        var excludedAt = (await _dbContext.TraderFollowExclusions
            .Where(e => userIds.Contains(e.UserId))
            .Select(e => new { e.UserId, e.TraderId, e.ExcludedAt })
            .ToListAsync()).ToDictionary(e => (e.UserId, e.TraderId), e => e.ExcludedAt);

        var now = DateTime.UtcNow;
        var added = 0;
        foreach (var f in catFollows)
        {
            foreach (var m in members.Where(m => m.Category == f.Category))
            {
                if (followed.Contains((f.UserId, m.Id)))
                    continue;
                if (IsMutedForCategory(excludedAt.TryGetValue((f.UserId, m.Id), out var at) ? at : null, f.FollowedAt))
                    continue;
                _dbContext.UserTraders.Add(new UserTrader { UserId = f.UserId, TraderId = m.Id, FollowedAt = now, ViaCategory = f.Category });
                followed.Add((f.UserId, m.Id));
                added++;
            }
        }
        if (added > 0)
        {
            await _dbContext.SaveChangesAsync();
            _logger.LogInformation("Category follows: added {Count} follows{For}", added, userId == null ? "" : $" for user {userId}");
        }
        return added;
    }

    public async Task<int> RemoveCategoryFollowsAsync(int userId, string category) =>
        await _dbContext.UserTraders
            .Where(ut => ut.UserId == userId && ut.ViaCategory == category)
            .ExecuteDeleteAsync();

    public async Task<int> UnfollowAllTradersAsync(int userId)
    {
        var followedTraders = await GetTradersByUserIdAsync(userId);
        var unfollowedCount = 0;

        foreach (var trader in followedTraders)
        {
            var success = await UnfollowTraderAsync(userId, trader.Id);
            if (success)
                unfollowedCount++;
        }

        var user = await _dbContext.Users.FindAsync(userId);
        if (user != null)
        {
            user.AutoFollowFomoTraders = false;
            user.AutoFollowPumpTraders = false;
            await _dbContext.SaveChangesAsync();
        }

        _logger.LogInformation("User {UserId} unfollowed {Count} traders (all)", userId, unfollowedCount);
        return unfollowedCount;
    }

    public async Task<bool> DeleteTraderAsync(int traderId)
    {
        var trader = await GetTraderByIdAsync(traderId);
        if (trader == null)
            return false;

        _dbContext.Traders.Remove(trader);
        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("Deleted trader {TraderId} ({Handle})", traderId, trader.Handle);
        return true;
    }

    public async Task<bool> DeleteTraderByHandleAsync(string handle, Platform platform = Platform.Fomo)
    {
        var trader = await GetTraderByHandleIgnoreCaseAsync(handle, platform);
        if (trader == null)
            return false;

        return await DeleteTraderAsync(trader.Id);
    }
}
