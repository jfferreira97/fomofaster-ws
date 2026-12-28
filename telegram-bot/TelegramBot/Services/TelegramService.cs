using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Data;
using TelegramBot.Hubs;
using TelegramBot.Models;

namespace TelegramBot.Services;

public class TelegramService : ITelegramService
{
    // Appended to limited (free-tier) alerts. PaymentPollerService keeps the price in it current.
    public static volatile string SubscribeFooter = "Full ticker, size and contract: /subscribe";

    private readonly TelegramSettings _settings;
    private readonly TelegramBotClient? _botClient;
    private readonly TelegramBotClient? _deprecatedBotClient;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<TelegramService> _logger;
    private readonly IHubContext<DashboardHub> _hubContext;
    private readonly ChainSettingsCache _chainSettingsCache;
    private readonly ActiveUserCache _activeUserCache;
    private readonly FeedService _feed;
    private readonly MonitorStore _monitor;
    private PaymentPollerService? _paymentPoller;

    public TelegramService(
        IOptions<TelegramSettings> settings,
        IServiceProvider serviceProvider,
        ILogger<TelegramService> logger,
        IHubContext<DashboardHub> hubContext,
        ChainSettingsCache chainSettingsCache,
        ActiveUserCache activeUserCache,
        FeedService feed,
        MonitorStore monitor)
    {
        _monitor = monitor;
        _settings = settings.Value;
        _serviceProvider = serviceProvider;
        _logger = logger;
        _hubContext = hubContext;
        _chainSettingsCache = chainSettingsCache;
        _activeUserCache = activeUserCache;
        _feed = feed;

        if (!string.IsNullOrEmpty(_settings.BotToken))
        {
            try
            {
                _botClient = new TelegramBotClient(_settings.BotToken);
                _logger.LogInformation("Telegram bot client initialized successfully");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialize Telegram bot client");
            }
        }
        else
        {
            _logger.LogWarning("Telegram bot token not configured");
        }

        // Deprecated (old) bot client — only present during the relaunch migration window.
        // Empty token = single-bot mode, same behavior as before this existed.
        if (!string.IsNullOrEmpty(_settings.DeprecatedBotToken))
        {
            try
            {
                _deprecatedBotClient = new TelegramBotClient(_settings.DeprecatedBotToken);
                _logger.LogInformation("Deprecated Telegram bot client initialized successfully");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialize deprecated Telegram bot client");
            }
        }
    }

    // GROUPCHAT relaunch banner: users still on the deprecated bot get this prepended to
    // every message it sends them, until they /start the new bot (IsOnNewBot flips true —
    // see UserService.AddOrUpdateUserAsync — and this stops appearing for them entirely).
    private const string DeprecationBanner =
        "🚨 THIS BOT IS BEING DEPRECATED. MOVE TO @GROUPCHAT\\_ALERTS\\_BOT 🚨\n" +
        "Just /start it — your whole setup (followed traders, settings, subscription) carries over automatically. Nothing is lost, nothing is destructive. Once you've switched, you can mute or block this old bot.";

    // Picks which bot client should message this user, and whether the deprecation
    // banner needs to ride along. Falls back to the primary client when there's no
    // deprecated one configured (single-bot mode) even if isOnNewBot is false — no live
    // migration in progress means nothing to nag about.
    private (TelegramBotClient? client, string message) ResolveForUser(bool isOnNewBot, string message)
    {
        if (isOnNewBot || _deprecatedBotClient == null)
            return (_botClient, message);

        return (_deprecatedBotClient, $"{DeprecationBanner}\n\n{message}");
    }

    public bool IsConfigured()
    {
        return _botClient != null;
    }

    // Alert fan-out: sends in flight per notification, and one limiter for the whole process
    // (several alerts can be fanning out at once) sized under Telegram's ~30 msg/s bulk limit.
    private const int MaxParallelSends = 8;
    // Same 25 msg/s budget as the old token bucket, but with two lanes: subscribers and trial users
    // (priority) are always served before free users, across every alert in flight — see PrioritySendLimiter.
    private static readonly PrioritySendLimiter SendLimiter = new(perSecond: 25, burst: 25);

    // Sends one alert, retrying once if Telegram says to slow down — before, a 429 just meant
    // that user silently missed the alert.
    // Chats Telegram has put under flood control, and until when. Skipped instantly, without a request or a send slot.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> FloodUntil = new();

    private async Task<int> SendWithRateLimitAsync(TelegramBotClient client, long chatId, string text, bool priority = false, ParseMode parseMode = ParseMode.Markdown, Telegram.Bot.Types.ReplyMarkups.IReplyMarkup? markup = null)
    {
        if (FloodUntil.TryGetValue(chatId, out var until))
        {
            if (until > DateTime.UtcNow) throw new ChatFloodControlException(chatId, (int)(until - DateTime.UtcNow).TotalSeconds);
            FloodUntil.TryRemove(chatId, out _);
        }
        for (var attempt = 0; ; attempt++)
        {
            await SendLimiter.AcquireAsync(priority);
            try
            {
                var sent = await client.SendTextMessageAsync(
                    chatId: chatId,
                    text: text,
                    parseMode: parseMode,
                    replyMarkup: markup,
                    disableWebPagePreview: true
                );
                return sent.MessageId;
            }
            catch (Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 429)
            {
                var wait = ex.Parameters?.RetryAfter ?? 1;
                if (wait > 10 || attempt > 0)
                {
                    // Telegram has put this chat under flood control, often for hours. Keep away until then: every
                    // attempt held one of the alert's send slots for 30 s (the paying users at the front of the queue
                    // looked stuck behind the free ones) and sending anyway can only make the penalty longer.
                    FloodUntil[chatId] = DateTime.UtcNow.AddSeconds(Math.Max(wait, 5));
                    _logger.LogWarning("Telegram flood control on chat {ChatId} for {Seconds}s: not sending to it until then", chatId, wait);
                    throw new ChatFloodControlException(chatId, wait);
                }
                _logger.LogWarning("Telegram rate limited a send to {ChatId}, retrying in {Seconds}s", chatId, wait);
                await Task.Delay(TimeSpan.FromSeconds(wait));
            }
            catch (Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 400 && ex.Message.Contains("parse entities", StringComparison.OrdinalIgnoreCase))
            {
                // A formatting slip shouldn't cost the user the alert: send it unformatted instead.
                _logger.LogWarning("Telegram couldn't parse the Markdown for {ChatId} ({Error}), sending as plain text", chatId, ex.Message);
                var plainText = parseMode == ParseMode.Html ? System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", "")) : text;
                var plain = await client.SendTextMessageAsync(chatId: chatId, text: plainText, replyMarkup: markup, disableWebPagePreview: true);
                return plain.MessageId;
            }
        }
    }

    public async Task SendNotificationToAllUsersAsync(NotificationRequest notification, string? contractAddress = null, Chain? chain = null, string? traderHandle = null, string? ticker = null, double? marketCap = null, NotificationType notificationType = NotificationType.Unknown, string? fomoWsTradeId = null, Platform platform = Platform.Fomo, double? usdAmount = null, string? tokenImage = null, string? traderImage = null, AlertTrace? trace = null, double? feedUsd = null, LockFacts? lockFacts = null, string? extraLink = null, PerpFacts? perp = null)
    {
        if (_botClient == null)
        {
            _logger.LogWarning("Telegram bot not configured, skipping message send");
            return;
        }

        var fanOutClock = System.Diagnostics.Stopwatch.StartNew();   // for the Monitoring tab
        using var scope = _serviceProvider.CreateScope();
        var userService = scope.ServiceProvider.GetRequiredService<IUserService>();
        var traderService = scope.ServiceProvider.GetRequiredService<ITraderService>();

        List<Models.User> users;
        Dictionary<int, FollowerFloors> followerThresholds = new();

        // CRITICAL: Filter by trader followers if trader handle provided - O(log n)
        if (!string.IsNullOrEmpty(traderHandle))
        {
            followerThresholds = await traderService.GetFollowerThresholdsForTraderHandleAsync(traderHandle, platform);

            if (followerThresholds.Count == 0)
            {
                _logger.LogInformation("No users following trader {Trader}, skipping notification", traderHandle);
                return;
            }

            // Get only active users who follow this trader — zero-DB-query read
            var allUsers = _activeUserCache.GetActiveUsers();
            users = allUsers.Where(u => followerThresholds.ContainsKey(u.Id)).ToList();

            _logger.LogInformation("Filtered to {Count} users following trader {Trader}", users.Count, traderHandle);
        }
        else
        {
            // No trader specified - send to all active users (backward compatible)
            users = _activeUserCache.GetActiveUsers();
        }

        // Per-trader alert floor, set on the manage page: only deliver trade-like activity
        // (Buy/Sell/Callout) to a follower whose MinValueUsd for this specific trader is
        // unset or met by this trade's USD size. Notifications with no known dollar amount
        // (thesis, repost, reply, trending) pass through untouched.
        if (usdAmount.HasValue
            && (notificationType is NotificationType.Buy or NotificationType.Sell or NotificationType.Callout)
            && followerThresholds.Count > 0)
        {
            users = users.Where(u =>
            {
                var minValueUsd = followerThresholds.GetValueOrDefault(u.Id).MinValueUsd;
                return !minValueUsd.HasValue || usdAmount.Value >= (double)minValueUsd.Value;
            }).ToList();
        }

        // Per-trader market cap floor, set on the manage page or the feed's trader card: a follower who set one for this
        // trader only gets this trader's alerts about a coin at or above it (any type: buys, sells, calls, theses...).
        // An alert that doesn't know the coin's market cap (none, or 0) goes through. In-memory only: the floors came with
        // the follower lookup above.
        if (marketCap is double knownCap && knownCap > 0 && followerThresholds.Count > 0)
        {
            users = users.Where(u =>
                !(followerThresholds.TryGetValue(u.Id, out var floors)
                  && floors.MinMarketCap is decimal minMarketCap
                  && knownCap < (double)minMarketCap)).ToList();
        }

        // Per-user chain preferences, set via /chains: a user who disabled this chain gets
        // nothing on it; one with a per-chain market cap floor set only gets it once the
        // token's market cap (when known) meets that floor; one who muted just Trending for
        // this chain (TrendingDisabled) keeps Buy/Sell/Callout but loses Trending here only.
        // Users with no row for this chain are unaffected (default: enabled, no minimum).
        // Reads straight from the in-memory ChainSettingsCache, not the DB — this runs on
        // every notification, so it must stay a plain dictionary lookup rather than a query.
        if (chain.HasValue)
        {
            var chainSettings = _chainSettingsCache.GetForChain(chain.Value);
            if (chainSettings.Count > 0)
            {
                users = users.Where(u =>
                {
                    if (!chainSettings.TryGetValue(u.Id, out var setting)) return true;
                    if (setting.IsDisabled) return false;
                    if (notificationType == NotificationType.CUSTOM_Trending && setting.TrendingDisabled) return false;
                    // The chain's floors are the general rule; a follower who set their own floor for THIS trader (Min $ / Min MCap in the
                    // Traders list) already got it applied above, and it wins over the chain's (owner's call, 2026-12-07: the more specific wins).
                    var own = followerThresholds.GetValueOrDefault(u.Id);
                    // per-chain minimum trade size: like the per-trader one, only for trade-like alerts with a known dollar amount
                    if (setting.MinValueUsd.HasValue && own.MinValueUsd is null && usdAmount.HasValue
                        && notificationType is NotificationType.Buy or NotificationType.Sell or NotificationType.Callout
                        && usdAmount.Value < (double)setting.MinValueUsd.Value) return false;
                    if (setting.MinMarketCap.HasValue && own.MinMarketCap is null && marketCap is double cap && cap > 0)   // 0 = FOMO's "unknown"
                        return cap >= (double)setting.MinMarketCap.Value;
                    return true;
                }).ToList();
            }
        }

        // Minimum token age, per user and per chain (the chain's own value wins over the user's general one). A user with no minimum
        // is never touched. The age comes from DexScreener's earliest pair for the token, cached for good once known; a token it has no
        // pair for yet counts as brand new. If the lookup does not answer in time, nobody is filtered: a slow API must never cost an alert.
        TokenAge? ageForText = null;   // also shown in the alert's link line
        var carriesToken = chain.HasValue && !string.IsNullOrEmpty(contractAddress)
            && notificationType is NotificationType.Buy or NotificationType.Sell or NotificationType.Callout or NotificationType.Thesis or NotificationType.CUSTOM_Trending or NotificationType.CUSTOM_Lock;
        if (carriesToken)
        {
            var ageSettings = _chainSettingsCache.GetForChain(chain.Value);
            int MinAgeFor(Models.User u) => ageSettings.TryGetValue(u.Id, out var s) && s.MinTokenAgeMinutes.HasValue ? s.MinTokenAgeMinutes.Value : u.MinTokenAgeMinutes;
            if (users.Any(u => MinAgeFor(u) > 0))
            {
                var age = await scope.ServiceProvider.GetRequiredService<TokenAgeService>().GetAgeAsync(chain.Value, contractAddress!, TimeSpan.FromMilliseconds(600));
                ageForText = age;
                if (age is not null)
                {
                    var ageMinutes = age.CreatedAt is DateTime created ? Math.Max(0, (DateTime.UtcNow - created).TotalMinutes) : 0;
                    users = users.Where(u => { var min = MinAgeFor(u); return min <= 0 || ageMinutes >= min; }).ToList();
                }
            }
        }

        // The age for the link line, when nobody's filter needed it: a short wait only the first time a token is seen (cached for good after
        // that), so the speed of the alert is not paid for on every message. No answer in time = the line simply has no age.
        if (ageForText is null && carriesToken)
            ageForText = await scope.ServiceProvider.GetRequiredService<TokenAgeService>().GetAgeAsync(chain!.Value, contractAddress!, TimeSpan.FromMilliseconds(250));

        // Repeat window: skip users who already got a Buy/Sell alert for this exact
        // trader+contract+side within their configured window (e.g. scrolling back
        // through history shouldn't re-surface the same signal on the same coin).
        if ((notificationType == NotificationType.Buy || notificationType == NotificationType.Sell)
            && !string.IsNullOrEmpty(traderHandle) && !string.IsNullOrEmpty(contractAddress))
        {
            var dbContextForThrottle = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var lastSentByChat = await dbContextForThrottle.SentMessages
                .Where(sm => sm.Notification.Trader == traderHandle
                          && sm.Notification.ContractAddress == contractAddress
                          && sm.Notification.Type == notificationType)
                .GroupBy(sm => sm.ChatId)
                .Select(g => new { ChatId = g.Key, LastSentAt = g.Max(sm => sm.SentAt) })
                .ToDictionaryAsync(x => x.ChatId, x => x.LastSentAt);

            users = users.Where(u =>
            {
                if (u.RepeatWindowMinutes <= 0) return true; // throttling disabled for this user
                if (!lastSentByChat.TryGetValue(u.ChatId, out var lastSentAt)) return true;
                return lastSentAt <= DateTime.UtcNow.AddMinutes(-u.RepeatWindowMinutes);
            }).ToList();
        }

        // Per-user notification-type preferences, set via /settings. Callout/Repost/Reply
        // share one Pump toggle by design — to a subscriber they're all just "pump activity
        // from people you follow". Types with no toggle (Deposit/Verified/Unknown) pass
        // through unfiltered.
        users = users.Where(u => notificationType switch
        {
            NotificationType.Buy or NotificationType.Sell => platform == Platform.Pump ? u.NotifyPumpBuySell : u.NotifyFomoBuySell,
            NotificationType.Thesis                        => u.NotifyFomoThesis,
            NotificationType.Callout or NotificationType.Repost or NotificationType.Reply => u.NotifyPumpCallouts,
            NotificationType.CUSTOM_Trending => u.NotifyTrending,
            NotificationType.CUSTOM_Lock => u.NotifyLocks && LockPasses(u, lockFacts),
            NotificationType.CUSTOM_Perp => u.NotifyPerps && PerpPasses(u, perp) && (perp == null || perp.PeakUsd >= (double)u.PerpMinUsd),
            NotificationType.CUSTOM_PerpTrending => u.NotifyPerpTrending && PerpPasses(u, perp),
            _ => true
        } && u.SetupState != SetupStates.Held).ToList();   // a new or returning user gets nothing until they pick whose alerts they want

        if (users.Count == 0)
        {
            _logger.LogWarning("No active users to send notification to");
            return;
        }

        var processedMessage = EscapeMarkdown(notification.Message);
        if (!string.IsNullOrEmpty(traderHandle))
        {
            // The trader's name links to their FOMO / pump.fun profile. Matched on the escaped
            // text (EscapeMarkdown turned "_" into "\_"), as a whole word, and with any "@" dropped.
            // The link text is the raw handle: legacy Markdown takes it literally, no escaping inside.
            var escapedHandle = EscapeMarkdown(traderHandle);
            var profileUrl = platform == Platform.Pump
                ? $"https://pump.fun/profile/{Uri.EscapeDataString(traderHandle)}"
                : $"https://fomo.family/profile/{Uri.EscapeDataString(traderHandle)}";
            var linkable = System.Text.RegularExpressions.Regex.IsMatch(traderHandle, @"^[A-Za-z0-9_.\-]+$");
            processedMessage = System.Text.RegularExpressions.Regex.Replace(
                processedMessage,
                $@"@?(?<![\w\\]){System.Text.RegularExpressions.Regex.Escape(escapedHandle)}(?![\w\\])",
                _ => linkable ? $"[{traderHandle}]({profileUrl})" : escapedHandle,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase
            );
        }

        string fullMessage;
        string obfuscatedMessage;

        // "?" rather than a default: labelling an unmapped chain SOL is exactly how Arc alerts
        // went out looking like Solana. Unknown should read as unknown.
        var chainLabel = chain?.ToString() ?? "?";

        // Fire bubble still marks Trending in the link line; buy/sell no longer gets one there.
        var typeBubble = notificationType switch
        {
            NotificationType.CUSTOM_Trending => "🔥 | ",
            _                                => ""
        };

        if (!string.IsNullOrEmpty(contractAddress))
        {
            // No mapping means ChainInfo has no slug, so every per-chain link we could build
            // would point at the wrong chain — the old Chain.SOL fallback sent Arc holders to
            // dexscreener.com/solana/0x…, a dead link. Fall back to the generic links, which
            // are at least true, rather than fabricating a chain.
            var tradeLinks = chain.HasValue ? TradeLinks(chain.Value, contractAddress) : GenericTradeLinks;

            fullMessage = $@"{processedMessage}

📝 Contract: `{contractAddress}`
🔗 {chainLabel} | {typeBubble}{tradeLinks}";

            var redactedCa = contractAddress.Length > 4
                ? contractAddress[..2] + new string('*', contractAddress.Length - 4) + contractAddress[^2..]
                : contractAddress;
            obfuscatedMessage = $@"{BuildObfuscatedText(notification.Message, traderHandle, ticker, marketCap)}

📝 Contract: `{redactedCa}`
🔗 {chainLabel} | {typeBubble}{GenericTradeLinks}

{SubscribeFooter}";
        }
        else
        {
            fullMessage = $@"{processedMessage}

🔗 {chainLabel} | {typeBubble}{GenericTradeLinks}";
            obfuscatedMessage = $@"{BuildObfuscatedText(notification.Message, traderHandle, ticker, marketCap)}

📝 Contract: `{new string('*', 44)}`
🔗 {chainLabel} | {typeBubble}{GenericTradeLinks}

{SubscribeFooter}";
        }

        // The token's age sits in the link line: "🔗 SOL | 🕐 6h | Axiom | ..." ("new" when no exchange lists it yet).
        if (ageForText is not null)
        {
            var linkHead = $"🔗 {chainLabel} | ";
            var withAge = linkHead + $"🕐 {TokenAgeService.Short(ageForText)} | ";
            fullMessage = fullMessage.Replace(linkHead, withAge);
            obfuscatedMessage = obfuscatedMessage.Replace(linkHead, withAge);
        }

        // A lock keeps the old FasterAlerts layout: the bold "… LOCKED" line, the contract, the bold duration line, then the links
        // (ours, then Solscan | Streamflow, which only the full alert carries: they name the token). Its age is in the first
        // line already, so the link line goes without it.
        if (notificationType == NotificationType.CUSTOM_Lock && !string.IsNullOrEmpty(contractAddress))
            (fullMessage, obfuscatedMessage) = LockMessages(notification.Message, contractAddress, chain, ticker, extraLink);

        // A callout of a perp or of a prediction market: no contract and no chain, so no coin links either.
        if (perp == null && !string.IsNullOrEmpty(extraLink) && string.IsNullOrEmpty(contractAddress))
        {
            fullMessage = $"{processedMessage}\n\n🔗 {extraLink}";
            obfuscatedMessage = $"{HideAmounts(BuildObfuscatedText(notification.Message, traderHandle, ticker, null))}\n\n🔗 {extraLink.Split(" | ")[0]}\n\n{SubscribeFooter}";
        }

        // Perps have no contract and no chain: the text and the market's page.
        if (perp != null)
            (fullMessage, obfuscatedMessage) = PerpMessages(processedMessage, BuildObfuscatedText(notification.Message, traderHandle, ticker, null), perp);

        // Global per-platform prefix — 👀 mirrors the FOMO logo, 💊 marks Pump-sourced
        // notifications. TRENDING and LOCK alerts come from neither platform, so they skip it entirely.
        if (notificationType is not (NotificationType.CUSTOM_Trending or NotificationType.CUSTOM_Lock or NotificationType.CUSTOM_PerpTrending))
        {
            var platformPrefix = platform == Platform.Pump ? "💊" : "👀";
            fullMessage = $"{platformPrefix} | {fullMessage}";
            obfuscatedMessage = $"{platformPrefix} | {obfuscatedMessage}";
        }

        static bool IsRNActive(Models.User u) =>
            u.IsRN4L || (u.IsRegisteredNurse && u.RNExpiresAt > DateTime.UtcNow);

        // Trial rides the same "full alerts" path as an active subscription — a live
        // in-memory DateTime comparison against the User object already loaded from
        // ActiveUserCache, no extra query. Naturally stops applying the instant the clock
        // passes TrialExpiresAt; nothing needs to "flip" this for the send-time decision
        // (PaymentPollerService's periodic sweep only exists to fire the one-time expiry
        // notice, not to maintain this check).
        static bool HasFullAccess(Models.User u) =>
            IsRNActive(u) || (u.TrialExpiresAt.HasValue && u.TrialExpiresAt.Value > DateTime.UtcNow);

        _paymentPoller ??= _serviceProvider.GetService<PaymentPollerService>();

        int successCount = 0;
        int failCount = 0;

        // Create Notification record in database
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var notificationRecord = new Models.Notification
        {
            Message = notification.Message,
            Ticker = ticker,
            Trader = traderHandle,
            ContractAddress = contractAddress,
            Chain = chain,
            SentAt = DateTime.UtcNow,
            MarketCapAtNotification = marketCap.HasValue ? (decimal)marketCap.Value : null,
            Type = notificationType,
            Platform = platform,
            FK_WsEvent_WsId = fomoWsTradeId,
            PerpEventId = perp?.EventId
        };
        // The web feed gets it now, ahead of the DB write and the Telegram fan-out.
        // feedUsd is only what the feed card shows (a repost/reply's bag size); usdAmount alone drives the per-user minimum above.
        _feed.Publish(notificationRecord, users.Select(u => u.ChatId), feedUsd ?? usdAmount, tokenImage, traderImage, perp);
        var publishedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();   // stage stamp: the web feed has it

        dbContext.Notifications.Add(notificationRecord);
        await dbContext.SaveChangesAsync();

        // RN4L first, then active RN, then free users — and within each of those tiers, whoever
        // interacted with the bot most recently goes first, since they're the most likely to
        // actually be looking at Telegram right now.
        users = users
            .OrderByDescending(u => u.IsRN4L)
            .ThenByDescending(u => HasFullAccess(u))
            .ThenByDescending(u => u.LastActiveAt ?? DateTime.MinValue)
            .ToList();

        // Build every user's message up front (sequentially: the pending-wallet cache and
        // the priority order above stay exactly as they were), then send in parallel.
        var outbox = new List<(Models.User User, TelegramBotClient Client, string Text)>(users.Count);
        foreach (var user in users)
        {
            string userMessage;
            if (HasFullAccess(user))
            {
                userMessage = fullMessage;
            }
            else
            {
                var pendingWallet = _paymentPoller?.PendingWalletCache.GetValueOrDefault(user.ChatId);
                userMessage = pendingWallet != null
                    ? obfuscatedMessage + $"\n\nYour pending payment wallet:\n`{pendingWallet}`"
                    : obfuscatedMessage;
            }
            var (targetClient, finalUserMessage) = ResolveForUser(user.IsOnNewBot, userMessage);
            if (targetClient == null) { failCount++; continue; }
            outbox.Add((user, targetClient, finalUserMessage));
        }

        // One at a time, the last of ~100 recipients got each alert ~10s after the first — and
        // on these tokens a follower's edge is gone within a couple of minutes. A few sends in
        // flight at once (started in the priority order above), under a process-wide rate
        // limit that keeps concurrent alerts together below Telegram's bulk cap.
        var paidTotal = outbox.Count(o => HasFullAccess(o.User));
        var live = _monitor.BeginLive(platform.ToString(), notificationType.ToString(), traderHandle, ticker, notification.Message,
            usdAmount, paidTotal, outbox.Count - paidTotal, publishedMs);
        using var gate = new SemaphoreSlim(MaxParallelSends);
        var floodSkipped = new System.Collections.Concurrent.ConcurrentBag<long>();   // chats Telegram has under flood control: skipped, not failed
        var results = await Task.WhenAll(outbox.Select(async item =>
        {
            await gate.WaitAsync();
            var paid = HasFullAccess(item.User);
            try
            {
                var messageId = await SendWithRateLimitAsync(item.Client, item.User.ChatId, item.Text, priority: paid);
                live.Finish(paid, true);
                return (item.User, MessageId: (int?)messageId, SentAt: DateTime.UtcNow, Blocked: false);
            }
            catch (Telegram.Bot.Exceptions.ApiRequestException apiEx) when (apiEx.Message.Contains("bot was blocked by the user") || apiEx.Message.Contains("user is deactivated") || apiEx.Message.Contains("chat not found"))
            {
                live.Finish(paid, false);
                return (item.User, MessageId: (int?)null, SentAt: DateTime.UtcNow, Blocked: true);
            }
            catch (ChatFloodControlException)
            {
                live.Finish(paid, false);   // already logged once when the flood control started; nothing was sent
                floodSkipped.Add(item.User.ChatId);
                return (item.User, MessageId: (int?)null, SentAt: DateTime.UtcNow, Blocked: false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send message to user {ChatId}", item.User.ChatId);
                live.Finish(paid, false);
                return (item.User, MessageId: (int?)null, SentAt: DateTime.UtcNow, Blocked: false);
            }
            finally
            {
                gate.Release();
            }
        }));

        // DbContext isn't thread-safe, so the bookkeeping happens here, after every send is done.
        var skippedCount = 0;
        foreach (var r in results)
        {
            if (r.MessageId is int messageId)
            {
                dbContext.SentMessages.Add(new Models.SentMessage
                {
                    NotificationId = notificationRecord.Id,
                    ChatId = r.User.ChatId,
                    MessageId = messageId,
                    SentAt = r.SentAt,
                    IsManuallyEdited = false,
                    IsSystemEdited = false,
                    EditedAt = null
                });
                successCount++;
            }
            else if (floodSkipped.Contains(r.User.ChatId))
            {
                skippedCount++;   // Telegram's own penalty on that chat, not a problem of ours: it must not turn the health light red
            }
            else
            {
                if (r.Blocked)
                {
                    _logger.LogWarning("User {ChatId} blocked the bot or is unavailable, deactivating user", r.User.ChatId);
                    await userService.DeactivateUserAsync(r.User.ChatId);
                }
                failCount++;
            }
        }

        // Save all SentMessage records in one batch
        await dbContext.SaveChangesAsync();

        // Get total active users for dashboard metadata
        var totalActiveUsers = await userService.GetAllActiveUsersAsync();

        // Broadcast notification to dashboard via SignalR
        await _hubContext.Clients.All.SendAsync("ReceiveNotification", new
        {
            id = notificationRecord.Id,
            message = notificationRecord.Message,
            ticker = notificationRecord.Ticker,
            trader = notificationRecord.Trader,

            contractAddress = notificationRecord.ContractAddress,
            chain = notificationRecord.Chain?.ToString(),
            sentAt = notificationRecord.SentAt,
            recipientCount = successCount,
            totalUsers = totalActiveUsers.Count,
            marketCapAtNotification = notificationRecord.MarketCapAtNotification
        });

        // Stage stamps for the Monitoring tab: when Telegram accepted the first message, the last paying user's, and the last.
        static long Ms(DateTime d) => new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var acks = results.Where(r => r.MessageId.HasValue).ToList();
        long? firstAck = acks.Count > 0 ? Ms(acks.Min(r => r.SentAt)) : null;
        long? lastAck = acks.Count > 0 ? Ms(acks.Max(r => r.SentAt)) : null;
        var paidAcks = acks.Where(r => HasFullAccess(r.User)).ToList();
        long? paidLastAck = paidAcks.Count > 0 ? Ms(paidAcks.Max(r => r.SentAt)) : null;
        _monitor.RecordAlert(new AlertRecord(DateTime.UtcNow, platform.ToString(), notificationType.ToString(), traderHandle, ticker, successCount, failCount,
            (int)fanOutClock.ElapsedMilliseconds, trace?.Via, trace?.SourceCreatedMs, trace?.SidecarRecvMs, trace?.ArrivedMs ?? 0, publishedMs, firstAck, paidLastAck, lastAck));

        _logger.LogInformation("✅ Notification sent to {Success}/{Total} users ({Failed} failed)",
            successCount, users.Count, failCount);

    }

    private static bool HasFullAccessNow(Models.User u) =>
        u.IsRN4L || (u.IsRegisteredNurse && u.RNExpiresAt > DateTime.UtcNow) || (u.TrialExpiresAt.HasValue && u.TrialExpiresAt.Value > DateTime.UtcNow);

    // X Major Interaction: who gets it = active users with the preference on, the owner like anyone else,
    // whose chain is not turned off or floored above this coin, minus whoever muted the account, the coin, or the coin from this account
    // (and the coins the owner removed for everyone). Paid and trial users first, then the rest, the same queue and rate limit as every alert.
    public async Task SendXMajorAlertAsync(XMajorAlert alert)
    {
        if (_botClient == null) return;
        try
        {
            var address = XMajorTelegram.NormalizeAddress(alert.Address);
            var users = _activeUserCache.GetActiveUsers().Where(u => u.NotifyXMajor && u.SetupState != SetupStates.Held).ToList();
            if (users.Count == 0) return;

            if (ChainInfo.FromAlias(alert.Chain) is Chain chain)
            {
                var chainSettings = _chainSettingsCache.GetForChain(chain);
                if (chainSettings.Count > 0)
                    users = users.Where(u => !chainSettings.TryGetValue(u.Id, out var s)
                        || (!s.IsDisabled && !(s.MinMarketCap.HasValue && alert.Mc > 0 && alert.Mc < (double)s.MinMarketCap.Value))).ToList();
            }

            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var who = alert.Who;
            // each user's own mutes; a coin removed for everyone never gets here (the sidecar asks api/internal/xmajor/removed first)
            var muted = (await db.XMajorDismissals.AsNoTracking()
                .Where(d => d.UserId != 0 && ((d.Kind == "token" && d.Address == address) || (d.Kind == "account" && d.Handle == who) || (d.Kind == "pair" && d.Handle == who && d.Address == address)))
                .Select(d => d.UserId).ToListAsync()).ToHashSet();
            users = users.Where(u => !muted.Contains(u.Id)).ToList();
            if (users.Count == 0) return;

            users = users.OrderByDescending(u => u.IsRN4L).ThenByDescending(HasFullAccessNow).ThenByDescending(u => u.LastActiveAt ?? DateTime.MinValue).ToList();
            var fullText = XMajorTelegram.Html(alert, true);
            var freeText = XMajorTelegram.Html(alert, false);
            var fullButtons = XMajorTelegram.Buttons(alert, true);
            var freeButtons = XMajorTelegram.Buttons(alert, false);
            var banner = System.Net.WebUtility.HtmlEncode(DeprecationBanner.Replace("\\_", "_")) + "\n\n";   // the banner is Markdown; this message is HTML

            using var gate = new SemaphoreSlim(MaxParallelSends);
            var blocked = new System.Collections.Concurrent.ConcurrentBag<long>();
            var sent = 0;
            await Task.WhenAll(users.Select(async u =>
            {
                var client = u.IsOnNewBot || _deprecatedBotClient == null ? _botClient : _deprecatedBotClient;
                if (client == null) return;
                var full = HasFullAccessNow(u);
                var text = (client == _deprecatedBotClient && !u.IsOnNewBot ? banner : "") + (full ? fullText : freeText);
                await gate.WaitAsync();
                try
                {
                    await SendWithRateLimitAsync(client, u.ChatId, text, priority: full, parseMode: ParseMode.Html, markup: full ? fullButtons : freeButtons);
                    Interlocked.Increment(ref sent);
                }
                catch (Telegram.Bot.Exceptions.ApiRequestException apiEx) when (apiEx.Message.Contains("bot was blocked by the user") || apiEx.Message.Contains("user is deactivated") || apiEx.Message.Contains("chat not found"))
                {
                    blocked.Add(u.ChatId);
                }
                catch (ChatFloodControlException) { }
                catch (Exception ex) { _logger.LogWarning(ex, "X Major alert to {ChatId} failed", u.ChatId); }
                finally { gate.Release(); }
            }));

            if (!blocked.IsEmpty)
            {
                var userService = scope.ServiceProvider.GetRequiredService<IUserService>();
                foreach (var chatId in blocked) await userService.DeactivateUserAsync(chatId);
            }
            _logger.LogInformation("X Major alert @{Who} -> {Symbol}: sent to {Sent}/{Total} users", alert.Who, alert.Symbol, sent, users.Count);
        }
        catch (Exception ex) { _logger.LogError(ex, "X Major alert fan-out failed"); }
    }

    public async Task SendTestMessageAsync(long chatId, string message)
    {
        if (_botClient == null)
        {
            throw new InvalidOperationException("Telegram bot not configured");
        }

        await _botClient.SendTextMessageAsync(
            chatId: chatId,
            text: message,
            parseMode: ParseMode.Markdown
        );

        _logger.LogInformation("✅ Test message sent to chat: {ChatId}", chatId);
    }

    private string? _cachedBotUsername;

    public async Task<string?> GetBotUsernameAsync()
    {
        if (_cachedBotUsername != null)
            return _cachedBotUsername;

        if (_botClient == null)
            return null;

        var me = await _botClient.GetMeAsync();
        _cachedBotUsername = me.Username;
        return _cachedBotUsername;
    }

    public async Task<object> GetUpdatesAsync()
    {
        if (_botClient == null)
        {
            throw new InvalidOperationException("Telegram bot not configured");
        }

        var updates = await _botClient.GetUpdatesAsync();
        return updates.Select(u => new
        {
            updateId = u.Id,
            message = u.Message != null ? new
            {
                chatId = u.Message.Chat.Id,
                text = u.Message.Text,
                from = u.Message.From != null ? new
                {
                    id = u.Message.From.Id,
                    username = u.Message.From.Username,
                    firstName = u.Message.From.FirstName
                } : null
            } : null
        }).ToList();
    }

    public async Task<bool> SendPlainMessageAsync(long chatId, string message, bool markdown = false, string? buttonText = null, string? buttonUrl = null)
    {
        if (_botClient == null)
        {
            _logger.LogWarning("Telegram bot not configured, cannot send plain message");
            return false;
        }

        try
        {
            bool isOnNewBot = true;
            if (_deprecatedBotClient != null)
            {
                using var lookupScope = _serviceProvider.CreateScope();
                var db = lookupScope.ServiceProvider.GetRequiredService<AppDbContext>();
                isOnNewBot = await db.Users.Where(u => u.ChatId == chatId).Select(u => u.IsOnNewBot).FirstOrDefaultAsync();
            }
            var (targetClient, finalMessage) = ResolveForUser(isOnNewBot, message);
            if (targetClient == null) return false;

            await targetClient.SendTextMessageAsync(
                chatId: chatId,
                text: finalMessage,
                parseMode: markdown ? ParseMode.Markdown : null,
                replyMarkup: buttonText != null && buttonUrl != null ? new InlineKeyboardMarkup(InlineKeyboardButton.WithUrl(buttonText, buttonUrl)) : null,
                disableWebPagePreview: true
            );

            _logger.LogInformation("Plain message sent to chat {ChatId}", chatId);
            return true;
        }
        catch (Telegram.Bot.Exceptions.ApiRequestException apiEx) when (apiEx.Message.Contains("bot was blocked by the user") || apiEx.Message.Contains("user is deactivated") || apiEx.Message.Contains("chat not found"))
        {
            // User blocked the bot or deleted their account - deactivate them
            _logger.LogWarning("User {ChatId} blocked the bot or is unavailable, deactivating user", chatId);

            using var scope = _serviceProvider.CreateScope();
            var userService = scope.ServiceProvider.GetRequiredService<IUserService>();
            await userService.DeactivateUserAsync(chatId);

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send plain message to chat {ChatId}", chatId);
            return false;
        }
    }

    // Escape Markdown special chars in the raw message before parsing — stray _, *, `, [
    // characters (including those shifted by invisible unicode) cause Telegram to throw
    // "Can't find end of entity". Do this first, then inject the intentional link.
    private static string EscapeMarkdown(string text) =>
        text.Replace("_", "\\_").Replace("*", "\\*").Replace("`", "\\`").Replace("[", "\\[");

    // Axiom and Terminal (Padre) are each omitted per-chain when that platform doesn't
    // support the chain (confirmed 2026-08-30: Axiom has no Base/Monad, Padre has no Monad)
    // rather than guessed. DexScreener always has a slug for every chain we track, so it
    // stays last as the one link that's always present.
    private static string TradeLinks(Chain chain, string contractAddress)
    {
        var parts = new List<string>();
        var axiomUrl = ChainInfo.AxiomUrl(chain, contractAddress);
        if (axiomUrl != null) parts.Add($"[Axiom]({axiomUrl})");

        var padreUrl = ChainInfo.PadreUrl(chain, contractAddress);
        if (padreUrl != null) parts.Add($"[Terminal]({padreUrl})");

        var dexUrl = ChainInfo.DexScreenerUrl(chain, contractAddress);
        if (dexUrl != null) parts.Add($"[Dexscreener]({dexUrl})");

        var pumpUrl = ChainInfo.PumpUrl(chain, contractAddress);
        if (pumpUrl != null) parts.Add($"[Pump.fun]({pumpUrl})");

        return string.Join(" | ", parts);
    }

    private const string GenericTradeLinks = "[Axiom](https://axiom.trade) | [Terminal](https://trade.padre.gg)";

    // A lock alert keeps the old FasterAlerts layout: the bold "… LOCKED" line, the contract, the bold duration line, then the
    // links (ours, then Solscan | Streamflow, which only the full alert carries: they name the token). The token's age is in
    // the first line already, so the link line goes without it. Free: the ticker becomes "coin", the contract is hidden.
    // Public so the dashboard can preview exactly what goes out (api/dashboard/locks).
    public static (string Full, string Free) LockMessages(string raw, string contractAddress, Chain? chain, string? ticker, string? extraLink)
    {
        static bool Plain(string s) => s.IndexOfAny(new[] { '_', '*', '`', '[' }) < 0;   // legacy Markdown: no escapes inside bold
        static string Head(string h)
        {
            var at = h.IndexOf(" LOCKED", StringComparison.Ordinal);
            if (!h.StartsWith("🔒 ", StringComparison.Ordinal) || at < 0) return EscapeMarkdown(h);
            var core = h[2..(at + 7)].Trim();
            return Plain(core) ? $"🔒 *{core}*{EscapeMarkdown(h[(at + 7)..])}" : EscapeMarkdown(h);
        }
        static string When(string w) =>
            System.Text.RegularExpressions.Regex.Replace(EscapeMarkdown(w), @"^⏰ For: ([^|*\\]+?) \|", m => $"⏰ For: *{m.Groups[1].Value}* |");

        var parts = raw.Split('\n', 2);
        var head = parts[0].Trim();
        var when = parts.Length > 1 ? parts[1].Trim() : "";
        var freeHead = string.IsNullOrEmpty(ticker) ? head : System.Text.RegularExpressions.Regex.Replace(head,
            @"(?<![A-Za-z0-9])" + System.Text.RegularExpressions.Regex.Escape(ticker) + @"(?![A-Za-z0-9])", "coin",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var chainLabel = chain?.ToString() ?? "?";
        var links = chain.HasValue ? TradeLinks(chain.Value, contractAddress) : GenericTradeLinks;
        var hiddenCa = contractAddress.Length > 4
            ? contractAddress[..2] + new string('*', contractAddress.Length - 4) + contractAddress[^2..]
            : contractAddress;

        var full = $@"{Head(head)}

📝 Contract: `{contractAddress}`
{When(when)}
🔗 {chainLabel} | {links}{(string.IsNullOrEmpty(extraLink) ? "" : " | " + extraLink)}";
        var free = $@"{Head(freeHead)}

📝 Contract: `{hiddenCa}`
{When(when)}
🔗 {chainLabel} | {GenericTradeLinks}

{SubscribeFooter}";
        return (full, free);
    }

    // The free version keeps who, which side and the leverage; the market, its price and every amount stay hidden.
    public static (string Full, string Free) PerpMessages(string processed, string freeText, PerpFacts perp)
    {
        var full = $"{processed}\n\n🔗 PERP | [Hyperliquid]({perp.Url})";
        var free = $"{HideAmounts(freeText)}\n\n🔗 PERP\n\n{SubscribeFooter}";
        return (full, free);
    }
    // "$37.5k" -> "$•••"; percentages stay
    public static string HideAmounts(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\$[\d,]+(?:\.\d+)?[km]?\+?", "$•••");

    // While perps are being tried (PerpAlerts=owner) only the owner and the users with the feature get them.
    private bool PerpPasses(Models.User u, PerpFacts? perp) => perp == null || perp.Everyone || u.Id == _settings.OwnerUserId || HasFeature(u, PerpService.Feature);
    public static bool HasFeature(Models.User u, string feature) =>
        (u.Features ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Contains(feature, StringComparer.OrdinalIgnoreCase);

    // A lock alert reaches this user only within their own limits (set on /manage). Unknown facts never filter anyone out.
    private static bool LockPasses(Models.User u, LockFacts? f)
    {
        if (f == null) return true;
        if (u.LockMinPercent is decimal minPct && f.PercentSupply is decimal pct && pct < minPct) return false;
        if (u.LockMinDays is int minDays && f.LockDays is double days && days < minDays) return false;
        if (u.LockMinMarketCap is decimal minMc && f.MarketCapUsd is double mc && mc < (double)minMc) return false;
        if (u.LockMaxMarketCap is decimal maxMc && f.MarketCapUsd is double mc2 && mc2 > (double)maxMc) return false;
        if (u.LockMaxTokenAgeHours is int maxAge && f.TokenCreatedAt is DateTime born && (DateTime.UtcNow - born).TotalHours > maxAge) return false;
        return true;
    }

    private static string BuildObfuscatedText(string rawMessage, string? traderHandle, string? ticker, double? marketCap)
    {
        var text = rawMessage;

        // Strip @handle — plain name only
        if (!string.IsNullOrEmpty(traderHandle))
            text = System.Text.RegularExpressions.Regex.Replace(
                text,
                System.Text.RegularExpressions.Regex.Escape($"@{traderHandle}"),
                traderHandle,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // Replace ticker symbol with "coin"
        if (!string.IsNullOrEmpty(ticker))
            text = System.Text.RegularExpressions.Regex.Replace(
                text,
                @"(?<![A-Za-z0-9])" + System.Text.RegularExpressions.Regex.Escape(ticker) + @"(?![A-Za-z0-9])",
                "coin",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // Hide buy size (dollar amount after "bought")
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"(?<=bought )\$[\d,]+\.?\d*",
            "****");

        // Escape markdown special chars
        text = text.Replace("_", "\\_").Replace("*", "\\*").Replace("`", "\\`").Replace("[", "\\[");

        return text;
    }
}

// Thrown instead of sending when Telegram has a chat under flood control (it answered "retry after" for a long time).
internal sealed class ChatFloodControlException : Exception
{
    public ChatFloodControlException(long chatId, int seconds) : base($"chat {chatId} is under Telegram flood control for {seconds}s") { }
}
