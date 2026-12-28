using Microsoft.EntityFrameworkCore;
using TelegramBot.Data;
using TelegramBot.Models;
using TelegramBot.Services;
using TelegramBot.Hubs;

var builder = WebApplication.CreateBuilder(args);

// Configure logging with timestamps
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddSimpleConsole(options =>
{
    options.TimestampFormat = "[yyyy-MM-dd HH:mm:ss] ";
    options.SingleLine = true;
});

// Add services to the container
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        // allowIntegerValues: false — the default accepts raw numbers for enum fields, so a
        // request could bind Chain/Platform to an undefined value like 999 and have it
        // persisted. The manage page only ever sends enum names, so nothing legitimate
        // depends on the integer form.
        options.JsonSerializerOptions.Converters.Add(
            new System.Text.Json.Serialization.JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddSignalR();

// Add database
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite("Data Source=fomofaster_ws.db")
           .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)));

// Register services
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<ReferralService>();
builder.Services.AddScoped<SubscriptionService>(); // the address and price behind /subscribe in the bot and the Subscribe button on /manage // referral codes: attribution, first-month price, per-code counts
builder.Services.AddScoped<PaymentSweepService>(); // dashboard Sweep All: USDC + SOL from payment wallets to the treasury, gas wallet pays the fees
builder.Services.AddScoped<ITraderService, TraderService>();
builder.Services.AddScoped<IChainSettingsService, ChainSettingsService>();
builder.Services.AddSingleton<ChainSettingsCache>();
builder.Services.AddSingleton<AccumulationService>();
builder.Services.AddSingleton<ChartCandleService>(); // candles for the Accumulation token chart: pump.fun, then GeckoTerminal, then our own trades // dashboard Accumulation tab: tokens the tracked traders keep buying over several days
builder.Services.AddSingleton<TokenAgeService>(); // how old a token is (DexScreener's earliest pair), for the minimum-token-age filters
builder.Services.AddSingleton<FeedService>(); // /feed: web twin of the Telegram alert stream (SSE)
builder.Services.AddSingleton<ITelegramService, TelegramService>();
builder.Services.AddSingleton<AppConfigService>();
builder.Services.AddSingleton<WebSessionService>();
builder.Services.AddScoped<DataNoticeFilter>();
builder.Services.AddSingleton<UserActivityService>(); // history of what each logged-in person does on the website (feed, manage), by chat id
builder.Services.AddScoped<UserActivityFilter>();
builder.Services.AddSingleton<TraderIntelService>(); // per-trader intel for /manage: live rating + offline public-profile data
builder.Services.AddSingleton<CandleClient>();
builder.Services.AddSingleton<PumpProfileClient>();
builder.Services.AddSingleton<SidecarFollowClient>(); // /manage "add a trader": the logged-in sidecars follow them on FOMO / pump.fun
builder.Services.AddHttpClient(SidecarFollowClient.HttpClientName);
builder.Services.AddHttpClient(PumpProfileClient.HttpClientName).RemoveAllLoggers();
builder.Services.AddHttpClient(CandleClient.HttpClientName).RemoveAllLoggers(); // a backfill is tens of thousands of requests; per-request logs would bury everything else
builder.Services.AddSingleton<TraderCategorizerService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<TraderCategorizerService>()); // re-rates and re-categorizes traders daily from replayed calls
builder.Services.AddSingleton<TraderStudyService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<TraderStudyService>()); // studies pump.fun traders we do not track (hidden) and promotes the ones a follower could profit from
// Background polling service(s). Normally just the one, against the primary bot token.
// During the GROUPCHAT relaunch migration, a second instance also runs against the
// deprecated (old) bot token so existing users aren't cut off mid-transition — both
// share the same DB/services, only /start's IsOnNewBot flip differs between them.
builder.Services.AddHostedService<TelegramBotPollingService>(); // primary bot, default params
builder.Services.AddHostedService<DeprecatedTelegramBotPollingService>(); // distinct type so the host doesn't collapse it with the primary registration above
builder.Services.AddSingleton<SolPriceService>(); // SOL/USD, stored on each payment when it is confirmed
builder.Services.AddHttpClient(SolPriceService.HttpClientName);
builder.Services.AddHttpClient(TelegramBot.Controllers.XMajorController.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(25)).RemoveAllLoggers();
builder.Services.AddSingleton<PaymentPollerService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<PaymentPollerService>()); // Solana payment polling + subscription expiry
builder.Services.AddSingleton<TrendingTunerService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<TrendingTunerService>()); // which traders count towards TRENDING (daily) and how many it takes (weekly)
builder.Services.AddSingleton<ConfluenceService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<ConfluenceService>()); // Multi-trader confluence -> TRENDING alerts
builder.Services.AddSingleton<PerpService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<PerpService>()); // perps of the followed traders on FOMO and pump.fun -> PERP alerts
builder.Services.AddSingleton<StreamflowLockService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<StreamflowLockService>()); // new Streamflow locks on Solana -> LOCK alerts
builder.Services.AddSingleton<WebAnalyticsService>(); // first-party landing-site analytics + /start attribution
builder.Services.AddHostedService<NotificationRetentionService>(); // Purges Notifications/SentMessages older than the repeat-window's max lookback
builder.Services.AddSingleton<SetupRatesService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<SetupRatesService>()); // alerts per hour per setup choice, every 30 min
builder.Services.AddScoped<SetupService>();
builder.Services.AddHostedService<SetupAutoStartService>(); // starts a new user's alerts when they never save the setup menu
builder.Services.AddSingleton<ActiveUserCache>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<ActiveUserCache>()); // In-memory active-user pool for the notification hot path
builder.Services.AddHttpClient(); // For Helius API calls and DexScreener API calls
builder.Services.AddSingleton<MonitorStore>(); // dashboard Monitoring tab: sidecar heartbeats, alert fan-out, site probes
builder.Services.AddHostedService<SiteProbeService>();
builder.Services.AddHostedService<ClockService>(); // NTP offset of this PC's clock, so speed numbers are on real time
builder.Services.AddSingleton<SourceWatchService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<SourceWatchService>()); // tells the owner on Telegram when FOMO or pump.fun alerts stop coming in

// Configure settings from appsettings.json or environment variables
builder.Services.Configure<TelegramSettings>(
    builder.Configuration.GetSection("Telegram"));
// Register Telegram Bot Client
builder.Services.AddSingleton<Telegram.Bot.ITelegramBotClient>(sp =>
{
    var settings = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TelegramSettings>>().Value;
    if (string.IsNullOrEmpty(settings.BotToken))
    {
        throw new InvalidOperationException("Telegram bot token not configured");
    }
    return new Telegram.Bot.TelegramBotClient(settings.BotToken);
});

var app = builder.Build();

// Apply database migrations automatically
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    dbContext.Database.Migrate();
    dbContext.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    // Finds one trader's trades on one coin without reading every trade (the bag size on reply/repost cards). Raw SQL, outside EF migrations.
    dbContext.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS \"IX_PumpEvents_Actor_Coin\" ON \"PumpEvents\" (\"ActorUserId\", \"CoinMint\")");
    await scope.ServiceProvider.GetRequiredService<WebAnalyticsService>().EnsureSchemaAsync(); // WebEvents + BotStarts (raw SQL, outside EF migrations)
    await scope.ServiceProvider.GetRequiredService<UserActivityService>().EnsureSchemaAsync(); // UserActivity (raw SQL, same way)
    await scope.ServiceProvider.GetRequiredService<TokenAgeService>().EnsureSchemaAsync(); // TokenAges (raw SQL, same way)

    // Category follows are materialized as UserTrader rows; catches up anything missing
    // (first run: backfills every existing category follow).
    await scope.ServiceProvider.GetRequiredService<ITraderService>().SyncCategoryFollowsAsync();
}

// Seed default config values
var appConfigService = app.Services.GetRequiredService<AppConfigService>();
await appConfigService.SeedDefaultsAsync();

await app.Services.GetRequiredService<FeedService>().SeedAsync(); // /feed history survives restarts

// Warm the in-memory chain-settings cache so the notification hot path never hits the DB
var chainSettingsCache = app.Services.GetRequiredService<ChainSettingsCache>();
await chainSettingsCache.LoadAsync();

// Configure the HTTP request pipeline

// Must be the first middleware so it wraps everything below it. This also suppresses the
// developer exception page that the host auto-adds in Development — without it, any
// unhandled exception on a Caddy-exposed route (/api/auth/*, /api/manage/*) renders the
// full stack trace, absolute source paths, and the caller's own request headers straight
// back to the internet. Errors are still logged server-side; only the body is withheld.
app.UseExceptionHandler(b => b.Run(async ctx =>
{
    ctx.Response.StatusCode = 500;
    await ctx.Response.WriteAsJsonAsync(new { status = "error", message = "Internal error" });
}));

// The public site reaches this backend only through Caddy and the Cloudflare tunnel, which pass just the paths below (C:\caddy\Caddyfile,
// @public). The backend enforces the same list itself, so one loose Caddy line can't open the rest: the dashboard and the admin API
// (grants, sweeps, broadcast, config) answer only this machine and the owner's tailnet (tailscale serve), never a request that came
// through the tunnel. Keep this list in step with the Caddyfile.
string[] publicExact = { "/manage", "/feed", "/api/feed/stream", "/api/track", "/robots.txt", "/ai.txt", "/llms.txt", "/.well-known/tdmrep.json", "/groupchat-logo.png" };
string[] publicPrefix = { "/api/feed/img/", "/api/auth/", "/api/manage/", "/r/", "/api/referral/", "/logos/", "/img/" };
static bool Tailnet(System.Net.IPAddress ip) { var b = ip.MapToIPv4().GetAddressBytes(); return b[0] == 100 && (b[1] & 0xC0) == 64; }   // 100.64.0.0/10
app.Use(async (ctx, next) =>
{
    var h = ctx.Request.Headers;
    var fwd = h["X-Forwarded-For"].ToString().Split(',')[0].Trim();
    // cloudflared always adds Cf-Ray / Cf-Connecting-Ip, and Caddy sets X-Forwarded-For to the visitor's public IP; tailscale serve sets a 100.x one
    var viaTunnel = h.ContainsKey("Cf-Ray") || h.ContainsKey("Cf-Connecting-Ip")
        || (fwd.Length > 0 && !(System.Net.IPAddress.TryParse(fwd, out var f) && (System.Net.IPAddress.IsLoopback(f) || Tailnet(f))));
    var remote = ctx.Connection.RemoteIpAddress;
    var trusted = !viaTunnel && remote != null && (System.Net.IPAddress.IsLoopback(remote) || Tailnet(remote));
    if (!trusted)
    {
        var p = ctx.Request.Path.Value ?? "";
        if (!publicExact.Any(x => string.Equals(p, x, StringComparison.OrdinalIgnoreCase))
            && !publicPrefix.Any(x => p.StartsWith(x, StringComparison.OrdinalIgnoreCase)))
        {
            ctx.Response.StatusCode = 404;
            return;
        }
    }
    await next();
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Anti-scraping / anti-model-ingestion signals on the two paid surfaces (see DataNotice).
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/manage") || ctx.Request.Path.StartsWithSegments("/api/manage"))
        DataNotice.ApplyHeaders(ctx.Response);
    await next();
});

// Enable static files for dashboard
app.UseStaticFiles();

// Dot-prefixed folders are hidden from UseStaticFiles, so the TDMRep policy is an endpoint.
app.MapGet("/.well-known/tdmrep.json", () => Results.Json(new[]
{
    new Dictionary<string, object> { ["location"] = "/", ["tdm-reservation"] = 1 }
}));

// no CORS policy: every page that calls this backend is served by it (same origin), and the sidecars call it server-side.
// AllowAnyOrigin let any web page open in a browser on this machine or the tailnet call the admin API.
app.UseAuthorization();
app.MapControllers();

// Map SignalR hub
app.MapHub<DashboardHub>("/dashboardHub");

// Dashboard endpoint
app.MapGet("/dashboard", async context =>
{
    context.Response.ContentType = "text/html";
    var html = await System.IO.File.ReadAllTextAsync("wwwroot/dashboard.html");
    await context.Response.WriteAsync(html);
});

// A referrer's private counts page. The secret in the path is the only credential, so keep it out of referrers, caches and indexes.
app.MapGet("/r/{token}", async context =>
{
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Cache-Control"] = "no-store";
    context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    context.Response.ContentType = "text/html";
    await context.Response.WriteAsync(await System.IO.File.ReadAllTextAsync("wwwroot/referral.html"));
});

// Self-service alert manager. ?t=<token> from the bot's /manage command is redeemed here
// for the session cookie, then redirected to the bare /manage to drop it from the URL.
// Not one-shot: Telegram prefetches links for previews and would burn a single-use token.
app.MapGet("/manage", async (HttpContext context, WebSessionService sessionService, UserActivityService activity) =>
{
    var linkToken = context.Request.Query["t"].ToString();
    if (!string.IsNullOrEmpty(linkToken))
    {
        var chatId = await sessionService.ValidateLoginLinkTokenAsync(linkToken);
        if (chatId != null)
        {
            var sessionToken = await sessionService.CreateTokenAsync(chatId.Value);
            activity.Log(chatId.Value, "login");
            context.Response.Cookies.Append(WebSessionService.CookieName, sessionToken, new CookieOptions
            {
                HttpOnly = true,
                // Caddy terminates TLS, so Request.IsHttps is false for every real request.
                Secure = true,
                SameSite = SameSiteMode.Lax,
                Expires = DateTimeOffset.UtcNow.AddDays(30),
                Path = "/"
            });
            context.Response.Redirect("/manage");
            return;
        }

        context.Response.Redirect("/manage?expired=1");
        return;
    }

    if (context.Request.Cookies.ContainsKey(WebSessionService.LegacyCookieName))
        context.Response.Cookies.Delete(WebSessionService.LegacyCookieName, new CookieOptions { Path = "/" });

    context.Response.ContentType = "text/html";
    var html = await System.IO.File.ReadAllTextAsync("wwwroot/manage.html");
    await context.Response.WriteAsync(html);
});

// Live alert feed, built to sit in a narrow window beside a trading terminal. Logged in (the
// /manage cookie) it mirrors the user's Telegram alerts; logged out it is the delayed demo.
app.MapGet("/feed", async context =>
{
    context.Response.ContentType = "text/html";
    context.Response.Headers.CacheControl = "no-cache";
    await context.Response.WriteAsync(await System.IO.File.ReadAllTextAsync("wwwroot/feed.html"));
});

app.MapGet("/", () => new { message = "GROUPCHAT Backend Running", version = "1.0.0" });

app.MapGet("/health", (ITelegramService telegramService) =>
{
    return new
    {
        status = "healthy",
        telegramConfigured = telegramService.IsConfigured()
    };
});

app.MapGet("/bot-info", async (ITelegramService telegramService) =>
{
    try
    {
        var updates = await telegramService.GetUpdatesAsync();
        return Results.Ok(new { status = "success", updates });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { status = "error", message = ex.Message });
    }
});

app.MapPost("/test-bot", async (ITelegramService telegramService, long chatId) =>
{
    try
    {
        await telegramService.SendTestMessageAsync(chatId, "🎉 Bot is working! This is a test message from GROUPCHAT.");
        return Results.Ok(new { status = "success", message = "Test message sent" });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { status = "error", message = ex.Message });
    }
});

// The dashboard is no longer opened in a browser at startup: on the server every restart (deploys, the watchdog) added a tab,
// and on 2026-12-19 the owner found 47 of them in one window.
Console.WriteLine("Dashboard: http://localhost:8000/dashboard");

app.Run();
