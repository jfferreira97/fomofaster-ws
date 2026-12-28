using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Data;
using TelegramBot.Hubs;
using TelegramBot.Models;

namespace TelegramBot.Services;

public class TelegramBotPollingService : BackgroundService
{
    private readonly TelegramBotClient? _botClient;
    private readonly TelegramBotClient? _adminBotClient;
    private readonly TelegramSettings _settings;

    // "Updates ...: our X account" with the link from configuration, or nothing when no link is configured.
    private string XLine(string lead) => string.IsNullOrWhiteSpace(_settings.XUrl) ? "" : $"\n\n{lead} [X]({_settings.XUrl.Trim()})";

    // /help's push for the live feed on the website, or nothing when no site is configured (Telegram:SiteUrl).
    private string FeedLine()
    {
        var site = _settings.SiteUrl?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(site)) return "";
        var shown = site.Replace("https://", "").Replace("http://", "");
        return $"\n\n*The live feed* shows every alert the moment we have it, before the Telegram messages go out, with filters and mutes: [{shown}/feed]({site}/feed). Open your settings once in that browser to sign in.";
    }

    // link = the user's smart link (SmartLinkAsync): their settings page, already signed in.
    // One way to the settings: the button under the message (owner 2026-12-16: no second link, no /site line, no emoji headers).
    private string HelpText(string price, int days, string link) => $@"*GROUPCHAT*

Your settings are one tap away (button below): traders, groups, alert types and chains, already signed in.{FeedLine()}

/app, /site, /manage - your live feed and settings, all in the app
/top - top tokens (e.g. /top 1h, /top sol 1d)
/subscribe - full alerts: ticker, size, contract ({price} SOL / {days} days){XLine("Updates and new features on")}

GROUPCHAT is not affiliated with FOMO or Pump.fun.";

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<TelegramBotPollingService> _logger;
    private readonly IHubContext<DashboardHub> _hubContext;

    // Which bot identity this instance is polling. During the GROUPCHAT relaunch, two
    // instances of this class run side by side — one per token — sharing everything else
    // (DB, services). Only /start's IsOnNewBot flip cares about the distinction.
    private readonly bool _isNewBotInstance;
    private int _offset = 0;
    private long _ownerChatId;

    // ChatId -> chain currently awaiting a typed min-market-cap reply (via /chains' $ button,
    // which sends a ForceReply prompt since Telegram buttons can't accept text input directly).
    // Cleared once the reply is consumed. In-memory only — losing a pending prompt on restart
    // just means the user re-taps the button, no real cost.

    // GROUPCHAT token contract address - update this when token launches
    // private const string TOKEN_CONTRACT_ADDRESS = "6gCEGUjPisdGFc6FhRGL43hoD263dRF81i2L3bo5bonk";

    public TelegramBotPollingService(
        IOptions<TelegramSettings> settings,
        IServiceProvider serviceProvider,
        ILogger<TelegramBotPollingService> logger,
        IHubContext<DashboardHub> hubContext,
        string? botToken = null,
        bool isNewBotInstance = true)
    {
        _settings = settings.Value;
        _serviceProvider = serviceProvider;
        _logger = logger;
        _hubContext = hubContext;
        _isNewBotInstance = isNewBotInstance;

        if (!string.IsNullOrEmpty(_settings.AdminBotToken))
            _adminBotClient = new TelegramBotClient(_settings.AdminBotToken);

        // botToken lets Program.cs stand up a second instance of this same service against
        // the deprecated bot during the relaunch migration; omitted (normal/single-bot case)
        // falls back to the configured primary token, same as before this existed.
        var effectiveToken = botToken ?? _settings.BotToken;
        if (!string.IsNullOrEmpty(effectiveToken))
        {
            _botClient = new TelegramBotClient(effectiveToken);
            _logger.LogInformation("Telegram polling service initialized ({Identity})", _isNewBotInstance ? "new bot" : "deprecated bot");
        }
        else
        {
            _logger.LogWarning("Bot token not configured, polling service will not start");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_botClient == null)
        {
            _logger.LogWarning("Bot client not initialized, polling service stopped");
            return;
        }

        _logger.LogInformation("Starting Telegram bot polling...");

        // Resolve owner ChatId and Username from DB at startup
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var owner = await dbContext.Users.FindAsync(_settings.OwnerUserId);
            if (owner != null)
            {
                _ownerChatId = owner.ChatId;
                _logger.LogInformation("Owner resolved: @{Username} ({ChatId})", owner.Username, _ownerChatId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve owner from DB UserId {UserId}", _settings.OwnerUserId);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var updates = await _botClient.GetUpdatesAsync(
                    offset: _offset,
                    timeout: 30,
                    cancellationToken: stoppingToken
                );

                foreach (var update in updates)
                {
                    _offset = update.Id + 1;
                    await HandleUpdateAsync(update);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Polling cancelled");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during polling");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }

        _logger.LogInformation("Telegram bot polling stopped");
    }

    private async Task HandleUpdateAsync(Update update)
    {
        try
        {
            var chatId = update.Message?.Chat.Id ?? update.CallbackQuery?.Message?.Chat.Id;
            if (chatId.HasValue)
                await TouchLastActiveAsync(chatId.Value, update.Message?.From ?? update.CallbackQuery?.From);

            if (update.Message is { } message)
            {
                await HandleMessageAsync(message);
            }
            else if (update.CallbackQuery is { } callbackQuery)
            {
                await HandleCallbackQueryAsync(callbackQuery);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling update {UpdateId}", update.Id);
        }
    }

    // No-op if the user doesn't exist yet (e.g. their very first /start, before the User row
    // is created) — that's fine, JoinedAt already covers "brand new" and their next message
    // picks LastActiveAt up from here on.
    private async Task TouchLastActiveAsync(long chatId, Telegram.Bot.Types.User? from)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Users.Where(u => u.ChatId == chatId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LastActiveAt, DateTime.UtcNow));

        // Keep @username and first name current on every message or button press, not only on /start,
        // so a rename on Telegram shows up everywhere. Private chats only (sender id == chat id), so a
        // group member's name never lands on a group row. Writes only when something changed.
        if (from == null || from.Id != chatId) return;
        var current = await db.Users.AsNoTracking()
            .Where(u => u.ChatId == chatId)
            .Select(u => new { u.Username, u.FirstName })
            .FirstOrDefaultAsync();
        if (current == null || (current.Username == from.Username && current.FirstName == from.FirstName)) return;

        await db.Users.Where(u => u.ChatId == chatId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.Username, from.Username)
                .SetProperty(u => u.FirstName, from.FirstName));
        _logger.LogInformation("User profile refreshed: ChatId={ChatId}, Username={Username}", chatId, from.Username);
    }

    private async Task HandleMessageAsync(Message message)
    {
        var chatId = message.Chat.Id;
        var text = message.Text?.Trim();

        _logger.LogInformation("Received message from {ChatId}: {Text}", chatId, text);

        if (string.IsNullOrEmpty(text))
            return;

        using var scope = _serviceProvider.CreateScope();
        var userService = scope.ServiceProvider.GetRequiredService<IUserService>();

        if (message.ReplyToMessage != null && await TryHandleNotificationReplyAsync(message, text, userService))
        {
            return;
        }
        else if (text.StartsWith("/"))
        {
            await HandleCommandAsync(message, userService);
        }
        else
        {
            await HandleFreeTextAsync(message);
        }
    }

    // Lets a user unfollow a trader, or set that trader's per-trader alert floors, by simply
    // replying "unfollow" / "setmin <amount>" / "setmc <market cap>" (with or without a leading slash) to one of
    // that trader's notifications — no need to know or type the handle. Only intercepts
    // replies to a notification that actually has a Trader attached (Buy/Sell/Thesis/
    // Callout/Repost/Reply); Trending alerts have Trader=null (they're cross-platform, not
    // tied to one trader — see ConfluenceService), so a reply to one just falls through to
    // normal handling, same as a reply to anything else the bot ever sent.
    private async Task<bool> TryHandleNotificationReplyAsync(Message message, string text, IUserService userService)
    {
        if (_botClient == null) return false;

        var normalized = text.TrimStart('/').Trim();
        var spaceIdx = normalized.IndexOf(' ');
        var word = (spaceIdx < 0 ? normalized : normalized[..spaceIdx]).ToLowerInvariant();

        var isUnfollow = word == "unfollow";
        var isSetMin = word == "setmin";
        var isSetMc = word == "setmc";
        if (!isUnfollow && !isSetMin && !isSetMc) return false;

        var chatId = message.Chat.Id;
        var repliedMessageId = message.ReplyToMessage!.MessageId;

        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var traderService = scope.ServiceProvider.GetRequiredService<ITraderService>();

        var sent = await dbContext.SentMessages
            .Include(s => s.Notification)
            .FirstOrDefaultAsync(s => s.ChatId == chatId && s.MessageId == repliedMessageId);

        var traderHandle = sent?.Notification.Trader;
        if (sent == null || string.IsNullOrEmpty(traderHandle))
            return false; // not a reply to a trader notification — let it fall through

        var trader = await traderService.GetTraderByHandleIgnoreCaseAsync(traderHandle, sent.Notification.Platform);
        if (trader == null)
        {
            await _botClient.SendTextMessageAsync(chatId, $"❌ Couldn't find {traderHandle} anymore — they may have been removed.");
            return true;
        }

        var user = await userService.GetUserByChatIdAsync(chatId);
        if (user == null)
        {
            await _botClient.SendTextMessageAsync(chatId, "❌ Please use /start first to register.");
            return true;
        }

        if (isUnfollow)
        {
            var unfollowed = await traderService.UnfollowTraderAsync(user.Id, trader.Id);
            await _botClient.SendTextMessageAsync(
                chatId,
                unfollowed ? $"✅ Unfollowed {trader.Handle}." : $"You weren't following {trader.Handle}."
            );
            return true;
        }

        var arg = spaceIdx < 0 ? "" : normalized[(spaceIdx + 1)..].Trim();

        // setmc: the market cap floor (the same one as the "Min MCap" box on /manage and the feed's trader card)
        if (isSetMc)
        {
            if (arg.Length == 0 || !TryParseMarketCapArg(arg, out var minCap))
            {
                await _botClient.SendTextMessageAsync(
                    chatId,
                    "❌ Reply with setmc <market cap>, e.g. \"setmc 100k\", \"setmc 1.2m\", or \"setmc off\" to clear it."
                );
                return true;
            }
            minCap = minCap is decimal c && Math.Round(c) > 0 ? Math.Round(c) : null;
            if (!await traderService.SetMinMarketCapAsync(user.Id, trader.Id, minCap))
            {
                await _botClient.SendTextMessageAsync(chatId, $"❌ You're not following {trader.Handle}, so there's no minimum to set. Follow them on /site first.");
                return true;
            }
            await _botClient.SendTextMessageAsync(chatId, minCap.HasValue
                ? $"✅ Minimum market cap for {trader.Handle} set to ${minCap.Value:N0}: their alerts on smaller coins won't reach you"
                : $"✅ Minimum market cap for {trader.Handle} cleared (alerts on every coin)");
            return true;
        }

        // setmin
        if (arg.Length == 0 || !TryParseMarketCapArg(arg, out var minValue))
        {
            await _botClient.SendTextMessageAsync(
                chatId,
                "❌ Reply with setmin <amount>, e.g. \"setmin 50k\", \"setmin 1.2m\", or \"setmin off\" to clear it."
            );
            return true;
        }

        var ok = await traderService.SetThresholdAsync(user.Id, trader.Id, minValue);
        if (!ok)
        {
            await _botClient.SendTextMessageAsync(chatId, $"❌ You're not following {trader.Handle}, so there's no minimum to set. Follow them on /site first.");
            return true;
        }

        var confirmText = minValue.HasValue
            ? $"✅ Minimum alert size for {trader.Handle} set to ${minValue.Value:N0}"
            : $"✅ Minimum alert size for {trader.Handle} cleared (alerts on everything)";
        await _botClient.SendTextMessageAsync(chatId, confirmText);
        return true;
    }

    private async Task HandleFreeTextAsync(Message message)
    {
        if (_botClient == null) return;

        var chatId = message.Chat.Id;
        var text = message.Text ?? "";
        var username = message.From?.Username ?? message.From?.FirstName ?? "unknown";

        // Read the owner's @ from the DB each time (they can rename on Telegram; HandleUpdateAsync keeps it current).
        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ownerUsername = await dbContext.Users.AsNoTracking()
            .Where(u => u.Id == _settings.OwnerUserId)
            .Select(u => u.Username)
            .FirstOrDefaultAsync();

        // Auto-reply to the user
        var supportText = !string.IsNullOrEmpty(ownerUsername)
            ? $"I'm a bot and can't chat, but your message was passed on to the developer. Try /site (your settings), /subscribe or /help. Anything else: @{ownerUsername}"
            : "I'm a bot and can't chat. Try /site (your settings), /subscribe or /help.";

        await _botClient.SendTextMessageAsync(
            chatId: chatId,
            text: supportText
        );

        // Forward to owner via admin bot
        if (_ownerChatId != 0 && _adminBotClient != null)
        {
            await _adminBotClient.SendTextMessageAsync(
                chatId: _ownerChatId,
                text: $"📩 Message from @{username} ({chatId}):\n\n{text}"
            );
        }
    }

    private static readonly System.Text.RegularExpressions.Regex Md2Special = new(@"([_*\[\]()~`>#+\-=|{}.!\\])", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static string Md2(string s) => Md2Special.Replace(s, "\\$1");
    private static string PriceText(decimal v) => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    // USDC amount as charged: whole numbers plain, otherwise 2 decimals ("32", "28.80").
    private static string UsdcText(decimal v) => v.ToString(v == Math.Truncate(v) ? "0" : "0.00", System.Globalization.CultureInfo.InvariantCulture);
    // The SOL amount as charged: up to 8 decimals (a code price like 0.405 must not be shown rounded), no trailing zeros.
    private static string SolText(decimal v) => v.ToString("0.########", System.Globalization.CultureInfo.InvariantCulture);
    private static async Task<(string Price, int Days)> ConfiguredPriceAsync(AppConfigService cfg) =>
        (PriceText(await cfg.GetSubscriptionPriceSolAsync()), await cfg.GetSubscriptionDaysAsync());   // SOL only: informational texts never show dollars or USDC

    // If Telegram rejects the formatting, resend the same text plain so a user never ends up with no message at all.
    private async Task SendWithFallbackAsync(long chatId, string text, ParseMode mode, IReplyMarkup? markup = null)
    {
        try
        {
            await _botClient!.SendTextMessageAsync(chatId: chatId, text: text, parseMode: mode, replyMarkup: markup, disableWebPagePreview: true);
        }
        catch (Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.Message.Contains("parse", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(ex, "Formatted message rejected for {ChatId}; resending plain", chatId);
            var plain = text.Replace("*", "").Replace("\\", "");
            await _botClient!.SendTextMessageAsync(chatId: chatId, text: plain, replyMarkup: markup, disableWebPagePreview: true);
        }
    }

    private static bool HasActiveSubscription(Models.User u) =>
        u.IsRN4L || (u.IsRegisteredNurse && u.RNExpiresAt > DateTime.UtcNow);

    // The smart link: the user's own sign-in link to the site. GET /manage redeems ?t= for the session cookie (a long-lived cookie),
    // so whoever taps it lands on their settings already signed in, without knowing any command. It is personal: sent only
    // in this chat. "_" is percent-encoded so a Markdown link around it is never read as italics.
    private async Task<string> SmartLinkAsync(long chatId)
    {
        return await _serviceProvider.GetRequiredService<WebSessionService>().ManageLinkAsync(chatId);
    }

    private async Task<InlineKeyboardMarkup> BuildManageButtonAsync(long chatId) =>
        new(InlineKeyboardButton.WithUrl("Go to app", await SmartLinkAsync(chatId)));   // the whole site (feed + settings), not just settings

    // Settings and chains were managed with inline buttons in chat; old messages still carry
    // them. They all live on the site now.
    private async Task HandleCallbackQueryAsync(CallbackQuery callbackQuery)
    {
        if (_botClient == null) return;
        if (callbackQuery.Data is { } data && data.StartsWith("xm:", StringComparison.Ordinal))
        {
            await HandleXMajorCallbackAsync(callbackQuery, data);
            return;
        }
        if (callbackQuery.Data is { } ob && ob.StartsWith("ob:", StringComparison.Ordinal))
        {
            await HandleSetupCallbackAsync(callbackQuery, ob);
            return;
        }
        await _botClient.AnswerCallbackQueryAsync(callbackQuery.Id, "Settings moved to the website: send /site", showAlert: true);
    }

    // The setup menu (SetupService): ob:t:<choice>:<kind> ticks or unticks one choice (the ticks live on the message's own buttons),
    // ob:go:<kind> saves what is ticked and turns the menu into a short confirmation with the settings button.
    private async Task HandleSetupCallbackAsync(CallbackQuery cq, string data)
    {
        var parts = data.Split(':');
        var m = cq.Message;
        try
        {
            if (m == null || parts.Length < 3) { await _botClient!.AnswerCallbackQueryAsync(cq.Id); return; }
            using var scope = _serviceProvider.CreateScope();
            var setup = scope.ServiceProvider.GetRequiredService<SetupService>();
            var kind = parts[^1].Length == 1 ? parts[^1][0] : 'b';
            var on = SetupService.OnFromKeyboard(m.ReplyMarkup);
            if (parts[1] == "t" && parts.Length == 4)
            {
                if (!on.Remove(parts[2])) on.Add(parts[2]);
                await setup.SaveDraftAsync(m.Chat.Id, on);
                await _botClient!.EditMessageReplyMarkupAsync(m.Chat.Id, m.MessageId, setup.MenuKeyboard(kind, on));
                await _botClient!.AnswerCallbackQueryAsync(cq.Id);
                return;
            }
            if (parts[1] != "go") { await _botClient!.AnswerCallbackQueryAsync(cq.Id); return; }
            if (on.Count == 0) { await _botClient!.AnswerCallbackQueryAsync(cq.Id, "Pick at least one", showAlert: false); return; }
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ChatId == m.Chat.Id);
            if (user == null) { await _botClient!.AnswerCallbackQueryAsync(cq.Id, "Send /start first"); return; }
            await setup.ApplyAsync(user.Id, on);
            await _botClient!.AnswerCallbackQueryAsync(cq.Id, "Saved");
            user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == user.Id);
            await _botClient!.EditMessageTextAsync(m.Chat.Id, m.MessageId, SetupService.DoneText(on, user), parseMode: ParseMode.Markdown,
                replyMarkup: new InlineKeyboardMarkup(InlineKeyboardButton.WithUrl("Open my settings", await SmartLinkAsync(m.Chat.Id))));
        }
        catch (Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.Message.Contains("not modified", StringComparison.OrdinalIgnoreCase))
        {
            try { await _botClient!.AnswerCallbackQueryAsync(cq.Id); } catch { }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Setup button {Data} failed for {ChatId}", data, m?.Chat.Id);
            try { await _botClient!.AnswerCallbackQueryAsync(cq.Id, "Something went wrong, try again"); } catch { }
        }
    }

    // The buttons under an X Major Interaction alert: xm:a|t|p:<alertId> mutes the account / the coin / the coin from that account for
    // this user (same rows as the feed's mutes), xm:u:<dismissalId>:<alertId> takes it back, xm:n is only a label.
    private async Task HandleXMajorCallbackAsync(CallbackQuery cq, string data)
    {
        var parts = data.Split(':');
        try
        {
            if (parts.Length < 2 || parts[1] == "n") { await _botClient!.AnswerCallbackQueryAsync(cq.Id); return; }
            var chatId = cq.Message?.Chat.Id ?? cq.From.Id;
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ChatId == chatId);
            var alertId = int.TryParse(parts[^1], out var aid) ? aid : 0;
            var alert = user is null || alertId == 0 ? null : await db.XMajorAlerts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == alertId);
            if (user is null || alert is null) { await _botClient!.AnswerCallbackQueryAsync(cq.Id, "Not available any more"); return; }
            var full = user.IsRN4L || (user.IsRegisteredNurse && user.RNExpiresAt > DateTime.UtcNow) || (user.TrialExpiresAt.HasValue && user.TrialExpiresAt.Value > DateTime.UtcNow);

            if (parts[1] == "u" && parts.Length == 4 && int.TryParse(parts[2], out var dismissalId))
            {
                await db.XMajorDismissals.Where(d => d.Id == dismissalId && d.UserId == user.Id).ExecuteDeleteAsync();
                await _botClient!.AnswerCallbackQueryAsync(cq.Id, "Unmuted");
                if (cq.Message is { } m1)
                    await _botClient!.EditMessageReplyMarkupAsync(m1.Chat.Id, m1.MessageId, XMajorTelegram.Buttons(alert, full));
                return;
            }
            if (parts[1] is not ("a" or "t" or "p") || (!full && parts[1] != "a")) { await _botClient!.AnswerCallbackQueryAsync(cq.Id); return; }

            var (kind, handle, address, label) = XMajorTelegram.MuteOf(alert, parts[1][0]);
            var row = await db.XMajorDismissals.FirstOrDefaultAsync(d => d.UserId == user.Id && d.Kind == kind && d.Handle == handle && d.Address == address);
            if (row is null)
            {
                row = new XMajorDismissal { UserId = user.Id, Kind = kind, Handle = handle, Address = address, At = DateTime.UtcNow };
                db.XMajorDismissals.Add(row);
                try { await db.SaveChangesAsync(); }
                catch (DbUpdateException)   // a double tap: the unique row is there already
                {
                    db.ChangeTracker.Clear();
                    row = await db.XMajorDismissals.FirstAsync(d => d.UserId == user.Id && d.Kind == kind && d.Handle == handle && d.Address == address);
                }
            }
            await _botClient!.AnswerCallbackQueryAsync(cq.Id, "Muted " + label);
            if (cq.Message is { } m2)
                await _botClient!.EditMessageReplyMarkupAsync(m2.Chat.Id, m2.MessageId, XMajorTelegram.MutedButtons(alert, label, row.Id));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "X Major button {Data} failed", data);
            try { await _botClient!.AnswerCallbackQueryAsync(cq.Id, "Couldn't do that, try again"); } catch { }
        }
    }

    private async Task HandleCommandAsync(Message message, IUserService userService)
    {
        if (_botClient == null)
            return;

        var chatId = message.Chat.Id;
        var command = message.Text?.Split(' ')[0].ToLower();

        using var scope = _serviceProvider.CreateScope();
        var traderService = scope.ServiceProvider.GetRequiredService<ITraderService>();

        switch (command)
        {
            case "/start":
                // a brand-new chat gets the setup menu, and its alerts start when it saves or after a few minutes; one that had blocked
                // the bot (inactive) and pressed Restart gets back the settings it had
                var startBefore = await userService.GetUserByChatIdAsync(chatId);
                var brandNew = startBefore == null;
                var cameBack = startBefore != null && !startBefore.IsActive;
                var newUser = await userService.AddOrUpdateUserAsync(
                    chatId,
                    message.From?.Username,
                    message.From?.FirstName,
                    isNewBot: _isNewBotInstance
                );

                // Attribution: remember which website button / link brought this /start (t.me/...?start=web_hero).
                try
                {
                    var startPayload = message.Text!.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault();
                    await scope.ServiceProvider.GetRequiredService<WebAnalyticsService>().RecordStartAsync(chatId, startPayload);
                    // A referral code can ride on the same link (r_<code>, or inside a website button's payload). Saved quietly, never announced.
                    if (ReferralService.FromStartPayload(startPayload) is { } startRef)
                        await scope.ServiceProvider.GetRequiredService<ReferralService>().AttachAsync(chatId, startRef);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not record /start payload"); }
                var startDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                if (brandNew) newUser.SetupState = SetupStates.Held;
                else if (cameBack && newUser.SetupState == SetupStates.Pending) newUser.SetupState = SetupStates.Done;
                // held, but with follows: they had chosen before they blocked the bot
                else if (newUser.SetupState == SetupStates.Held && (await startDb.UserCategoryFollows.AnyAsync(f => f.UserId == newUser.Id)
                    || await startDb.UserTraders.AnyAsync(f => f.UserId == newUser.Id)))
                {
                    newUser.SetupState = SetupStates.Done;
                    cameBack = true;
                }
                if (newUser.SetupState != SetupStates.Held) newUser.SetupDueAt = null;
                else if (!(newUser.SetupDueAt > DateTime.UtcNow)) newUser.SetupDueAt = DateTime.UtcNow + SetupService.StartsAfter;
                await startDb.Users.Where(u => u.Id == newUser.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.SetupState, newUser.SetupState).SetProperty(u => u.SetupDueAt, newUser.SetupDueAt));

                // One-shot free trial: only on the NEW bot, only if this chat has never had
                // one before (TrialExpiresAt still null), and only if they're not already a
                // paying subscriber (no point granting a trial on top of real access). Applies
                // to an old-bot user migrating over for the first time. A new signup's starts with
                // their alerts instead (SetupService.ApplyAsync), so none of it runs out unseen.
                var trialGranted = false;
                if (_isNewBotInstance
                    && newUser.SetupState != SetupStates.Held
                    && newUser.TrialExpiresAt == null
                    && !HasActiveSubscription(newUser))
                {
                    var trialCfg = scope.ServiceProvider.GetRequiredService<AppConfigService>();
                    var trialHours = await trialCfg.GetNewBotTrialHoursAsync();
                    var trialExpiresAt = DateTime.UtcNow.AddHours(trialHours);
                    await userService.GrantTrialAsync(chatId, trialExpiresAt);
                    newUser.TrialExpiresAt = trialExpiresAt;
                    trialGranted = true;
                }

                // New or returning, make sure the alert pipeline sees this user right away.
                try { await scope.ServiceProvider.GetRequiredService<ActiveUserCache>().RefreshNowAsync(); }
                catch (Exception cacheEx) { _logger.LogWarning(cacheEx, "Active user cache refresh after /start failed"); }

                var (startPrice, startDays) = await ConfiguredPriceAsync(scope.ServiceProvider.GetRequiredService<AppConfigService>());
                // the smart link: the button under the message signs the user in
                var smart = await SmartLinkAsync(chatId);
                // one way to the settings: the button under the message (owner 2026-12-16)
                var settingsLine = cameBack ? "\n\nYour alerts are on again, with the settings you had." : "";
                string welcome;
                if (newUser.SetupState != SetupStates.Done)
                {
                    // the welcome IS the setup: whose alerts they want, ticked from the defaults, a link to do it on the site instead
                    var setup = scope.ServiceProvider.GetRequiredService<SetupService>();
                    var kind = brandNew ? 'n' : 'b';
                    await SendWithFallbackAsync(chatId, setup.MenuText(kind, newUser, smart), ParseMode.Markdown, setup.MenuKeyboard(kind, await setup.CurrentAsync(newUser)));
                    welcome = "";
                }
                else if (trialGranted)
                {
                    welcome = $@"*Welcome back to the new GROUPCHAT.*

Your follows came with you. Your free trial is on, everything unlocked. After it: {startPrice} SOL for {startDays} days, no auto-renew (/subscribe).{settingsLine}";
                }
                else if (HasActiveSubscription(newUser))
                {
                    welcome = (newUser.IsRN4L
                        ? "*You're back.* Full access, no end date."
                        : $"*You're back.* Full access until {newUser.RNExpiresAt!.Value:yyyy-MM-dd HH:mm} UTC.") + settingsLine;
                }
                else if (newUser.TrialExpiresAt != null && newUser.TrialExpiresAt > DateTime.UtcNow)
                {
                    welcome = "*You're back.* Your free trial is still on." + settingsLine;
                }
                else
                {
                    welcome = $"*You're back.* Full access isn't active on this account, so alerts show limited details. {startPrice} SOL for {startDays} days: /subscribe" + settingsLine;
                }

                if (welcome.Length > 0)
                    await SendWithFallbackAsync(chatId, welcome, ParseMode.Markdown, new InlineKeyboardMarkup(InlineKeyboardButton.WithUrl("Open my settings", smart)));

                // Broadcast new user to dashboard via SignalR
                await _hubContext.Clients.All.SendAsync("UserJoined", new
                {
                    chatId = newUser.ChatId,
                    username = newUser.Username,
                    firstName = newUser.FirstName,
                    joinedAt = newUser.JoinedAt,
                    isActive = newUser.IsActive
                });

                _logger.LogInformation("User started bot: ChatId={ChatId}, Username={Username}",
                    chatId, message.From?.Username);
                break;

            case "/help":
                var (helpPrice, helpDays) = await ConfiguredPriceAsync(scope.ServiceProvider.GetRequiredService<AppConfigService>());
                await SendWithFallbackAsync(chatId, HelpText(helpPrice, helpDays, await SmartLinkAsync(chatId)), ParseMode.Markdown, await BuildManageButtonAsync(chatId));
                break;

            // /site is the one users are told about; /manage stays for everyone who already knows it; /app since 2026-12-17 (GROUPCHAT is "the app" from now on)
            case "/app":
            case "/site":
            case "/manage":
                await _botClient.SendTextMessageAsync(
                    chatId: chatId,
                    text: "Your live feed and settings, all in the app.",
                    replyMarkup: await BuildManageButtonAsync(chatId),
                    disableWebPagePreview: true
                );
                break;

            // Moved to the manage page. Typed /unfollow lands here too; replying "unfollow" to an
            // alert is handled earlier (TryHandleNotificationReplyAsync) and still works.
            case "/list":
            case "/mytraders":
            case "/follow":
            case "/unfollow":
            case "/autofollow":
            case "/settings":
            case "/repeatwindow":
            case "/chains":
                await _botClient.SendTextMessageAsync(
                    chatId: chatId,
                    text: "That's on your settings page now: follow traders and categories, alert types, chains and repeat alerts, all in one place. /site gets you there any time.\n\nTip: reply \"unfollow\", \"setmin 50k\" or \"setmc 100k\" to any alert to act on that trader.",
                    replyMarkup: await BuildManageButtonAsync(chatId),
                    disableWebPagePreview: true
                );
                break;

            // case "/ca":
            //     await _botClient.SendTextMessageAsync(
            //         chatId: chatId,
            //         text: $"`{TOKEN_CONTRACT_ADDRESS}`",
            //         parseMode: ParseMode.Markdown
            //     );
            //     break;

            case "/top":
                var topArgs = message.Text?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (topArgs == null || topArgs.Length < 2)
                {
                    await _botClient.SendTextMessageAsync(
                        chatId: chatId,
                        text: $"Usage: `/top [chains] <period>`\n\nExamples:\n`/top 1h` - All chains, 1 hour\n`/top sol 1d` - Solana only\n`/top sol,monad 6h` - Multiple chains\n\nChains: {ChainInfo.ChainListForHelp()}",
                        parseMode: ParseMode.Markdown
                    );
                    break;
                }

                // Parse arguments: chains and period can be in any order
                List<Chain> chainFilters = new();
                TimeSpan? period = null;
                string periodDisplay = "";

                foreach (var arg in topArgs.Skip(1))
                {
                    var argLower = arg.Trim().ToLower();

                    // Try parse as period first
                    if (argLower.EndsWith("h") && int.TryParse(argLower[..^1], out var hours) && hours > 0 && hours <= 168)
                    {
                        period = TimeSpan.FromHours(hours);
                        periodDisplay = hours == 1 ? "1 hour" : $"{hours} hours";
                    }
                    else if (argLower.EndsWith("d") && int.TryParse(argLower[..^1], out var days) && days > 0 && days <= 30)
                    {
                        period = TimeSpan.FromDays(days);
                        periodDisplay = days == 1 ? "1 day" : $"{days} days";
                    }
                    else
                    {
                        // Try parse as chain(s)
                        var chainParts = argLower.Split(',', StringSplitOptions.RemoveEmptyEntries);
                        foreach (var chainStr in chainParts)
                        {
                            var trimmed = chainStr.Trim();
                            Chain? parsedChain = ChainInfo.FromAlias(trimmed);

                            if (parsedChain.HasValue && !chainFilters.Contains(parsedChain.Value))
                            {
                                chainFilters.Add(parsedChain.Value);
                            }
                        }
                    }
                }

                // Default to 24h if no period specified
                if (period == null)
                {
                    period = TimeSpan.FromDays(1);
                    periodDisplay = "24 hours";
                }

                using (var scopeTop = _serviceProvider.CreateScope())
                {
                    var dbContextTop = scopeTop.ServiceProvider.GetRequiredService<AppDbContext>();
                    var cutoff = DateTime.UtcNow - period.Value;

                    // Build query with optional chain filter
                    var query = dbContextTop.Notifications
                        .Where(n => n.SentAt >= cutoff && n.Ticker != null);

                    if (chainFilters.Count > 0)
                    {
                        query = query.Where(n => n.Chain != null && chainFilters.Contains(n.Chain.Value));
                    }

                    // Query notifications in time range, group by ticker, get latest CA and Chain for each
                    var tokenStats = await query
                        .GroupBy(n => n.Ticker)
                        .Select(g => new
                        {
                            Ticker = g.Key,
                            TotalTrades = g.Count(),
                            BuyCount = g.Count(n => n.Message.Contains("bought")),
                            SellCount = g.Count(n => n.Message.Contains("sold")),
                            DepositCount = g.Count(n => n.Message.Contains("deposited")),
                            ContractAddress = g.OrderByDescending(n => n.SentAt)
                                .Select(n => n.ContractAddress)
                                .FirstOrDefault(ca => ca != null),
                            Chain = g.OrderByDescending(n => n.SentAt)
                                .Select(n => n.Chain)
                                .FirstOrDefault()
                        })
                        .OrderByDescending(x => x.TotalTrades)
                        .Take(20)
                        .ToListAsync();

                    if (tokenStats.Count == 0)
                    {
                        await _botClient.SendTextMessageAsync(
                            chatId: chatId,
                            text: $"📊 No token activity in the last {periodDisplay}.",
                            parseMode: ParseMode.Markdown
                        );
                        break;
                    }

                    var lines = new List<string>();
                    for (int i = 0; i < tokenStats.Count; i++)
                    {
                        var stat = tokenStats[i];
                        var medal = i switch { 0 => "🥇", 1 => "🥈", 2 => "🥉", _ => $"{i + 1}." };

                        string caDisplay = !string.IsNullOrEmpty(stat.ContractAddress)
                            ? $"\n`{stat.ContractAddress}`"
                            : "";

                        var chainStr = stat.Chain.HasValue ? $" - {stat.Chain.Value}" : "";
                        var depositPart = stat.DepositCount > 0 ? $", {stat.DepositCount} ➕" : "";
                        lines.Add($"{medal} *{stat.Ticker}*{chainStr} - {stat.TotalTrades} trades ({stat.BuyCount} 🟢, {stat.SellCount} 🔴{depositPart}){caDisplay}");
                    }

                    // Build header with chain filter info
                    var chainInfo = chainFilters.Count > 0
                        ? $" ({string.Join(", ", chainFilters)})"
                        : " (All Chains)";
                    var topMessage = $"📊 *Top Tokens*{chainInfo} (Last {periodDisplay})\n\n{string.Join("\n\n", lines)}";

                    await SendWithFallbackAsync(chatId, topMessage, ParseMode.Markdown);
                }
                break;

            case "/subscribe":
                using (var subscribeScope = _serviceProvider.CreateScope())
                {
                    // The same service the website's Subscribe button uses: price (first-month code price included), an address that is
                    // still open, or a new one.
                    var quote = await subscribeScope.ServiceProvider.GetRequiredService<SubscriptionService>().GetOrCreateAsync(chatId);
                    if (quote.Status == "no_user") break;

                    if (quote.Status == "active")
                    {
                        var until = quote.Lifetime ? "forever" : quote.ActiveUntil!.Value.ToString("yyyy-MM-dd HH:mm UTC");
                        await _botClient.SendTextMessageAsync(
                            chatId: chatId,
                            text: $"✅ You already have full access ({until}). You can renew during the last {PaymentPollerService.RenewalReminderDays} days.",
                            parseMode: ParseMode.Markdown
                        );
                        break;
                    }

                    var priceText = SolText(quote.Amount);
                    // The payment message is the one place that offers USDC next to SOL (when the address was opened with a USDC amount).
                    var payAmounts = quote.AmountUsdc is > 0
                        ? "*" + Md2(priceText + " SOL") + "*" + Md2(" or ") + "*" + Md2(UsdcText(quote.AmountUsdc.Value) + " USDC") + "*" + Md2(" on Solana")
                        : "*" + Md2(priceText + " SOL") + "*";
                    var renewLine = quote.Renewing ? Md2($"You still have time left on your plan. The new {quote.Days} days are added on top, so nothing is lost.") + "\n\n" : "";

                    string PaymentText(string headline, string address, string price) =>
                        headline + "\n\n" + renewLine +
                        Md2("Send ") + payAmounts + Md2(" to this address (tap to copy):") + "\n\n" +
                        "`" + address + "`\n\n" +
                        Md2("Full access starts right away, and there's no auto-renew.");

                    // A button to the website, signed in with the user's own link (the pay screen is on the Subscribe button there).
                    var payMarkup = new InlineKeyboardMarkup(InlineKeyboardButton.WithUrl("Pay on the website", await SmartLinkAsync(chatId)));

                    if (quote.Reused)
                    {
                        var timeLeft = quote.ExpiresAt - DateTime.UtcNow;
                        var expiryDisplay = timeLeft.TotalMinutes >= 60
                            ? $"{(int)timeLeft.TotalHours}h {timeLeft.Minutes}m"
                            : $"{(int)timeLeft.TotalMinutes}m";
                        await SendWithFallbackAsync(chatId,
                            PaymentText("Your payment address is still active \\(*" + Md2(expiryDisplay) + "* left\\):", quote.Address, priceText),
                            ParseMode.MarkdownV2, payMarkup);
                        break;
                    }

                    await SendWithFallbackAsync(chatId,
                        PaymentText("*Unlock full alerts: " + Md2(priceText + " SOL") + " for " + quote.Days + " days*", quote.Address, priceText),
                        ParseMode.MarkdownV2, payMarkup);
                }
                break;

            case "/ref":
            {
                // Hidden on purpose: not in /help, not in the welcome message, not in any menu. For people who were handed a code by word of mouth.
                var refArg = message.Text?.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault();
                if (string.IsNullOrWhiteSpace(refArg))
                {
                    await _botClient.SendTextMessageAsync(chatId: chatId, text: "Usage: /ref CODE");
                    break;
                }
                var refResult = await scope.ServiceProvider.GetRequiredService<ReferralService>().AttachAsync(chatId, refArg);
                await _botClient.SendTextMessageAsync(chatId: chatId, text: refResult switch
                {
                    AttachResult.Attached => "✅ Code saved.",
                    AttachResult.AlreadyHasCode => "You already have a code on your account.",
                    AttachResult.Throttled => "Too many tries. Please try again in an hour.",
                    _ => "❌ That code isn't valid."
                });
                break;
            }

            default:
                await _botClient.SendTextMessageAsync(
                    chatId: chatId,
                    text: "❓ Unknown command. Use /help to see available commands.",
                    parseMode: ParseMode.Markdown
                );
                break;
        }
    }

    // "off"/"none"/"clear" (or 0) clear the floor (value = null, returns true). Otherwise reads a plain or k/m/b-suffixed
    // dollar amount, the way the website's boxes do: "50k", "1.2m", "$250,000", "1,5m" (a decimal comma). "250.000" without
    // a suffix could be 250 or 250,000, so it is refused, as is anything over $1T.
    private static bool TryParseMarketCapArg(string input, out decimal? value)
    {
        value = null;
        var s = input.Trim().ToLowerInvariant().Replace("$", "").Replace(" ", "").Replace("_", "");
        if (s is "off" or "none" or "clear") return true;

        var multiplier = 1m;
        if (s.EndsWith("k")) { multiplier = 1_000m; s = s[..^1]; }
        else if (s.EndsWith("m")) { multiplier = 1_000_000m; s = s[..^1]; }
        else if (s.EndsWith("b")) { multiplier = 1_000_000_000m; s = s[..^1]; }

        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d{1,3}(,\d{3})+(\.\d+)?$")) s = s.Replace(",", "");   // 250,000
        else if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d+,\d{1,2}$")) s = s.Replace(',', '.');          // 1,5m
        else if (s.Contains(',')) return false;
        if (multiplier == 1m && System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d+\.\d{3}$")) return false;      // 250.000: unclear
        if (!System.Text.RegularExpressions.Regex.IsMatch(s, @"^(\d+(\.\d*)?|\.\d+)$")) return false;

        var num = decimal.Parse(s, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture) * multiplier;
        if (num > 1_000_000_000_000m) return false;
        value = num > 0 ? num : null;   // 0 = no minimum
        return true;
    }

}

// A distinct concrete type is required here, not just a second factory-based
// registration of TelegramBotPollingService itself — the generic host collapses two
// IHostedService registrations that resolve to the same concrete implementation type
// down to one, silently dropping the second. Subclassing sidesteps that entirely.
public class DeprecatedTelegramBotPollingService : TelegramBotPollingService
{
    public DeprecatedTelegramBotPollingService(
        IOptions<TelegramSettings> settings,
        IServiceProvider serviceProvider,
        ILogger<TelegramBotPollingService> logger,
        IHubContext<DashboardHub> hubContext)
        : base(settings, serviceProvider, logger, hubContext, settings.Value.DeprecatedBotToken, isNewBotInstance: false)
    {
    }
}
