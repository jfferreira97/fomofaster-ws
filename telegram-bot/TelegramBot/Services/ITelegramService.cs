using TelegramBot.Models;

namespace TelegramBot.Services;

public interface ITelegramService
{
    Task SendNotificationToAllUsersAsync(NotificationRequest notification, string? contractAddress = null, Chain? chain = null, string? traderHandle = null, string? ticker = null, double? marketCap = null, NotificationType notificationType = NotificationType.Unknown, string? fomoWsTradeId = null, Platform platform = Platform.Fomo, double? usdAmount = null, string? tokenImage = null, string? traderImage = null, AlertTrace? trace = null, double? feedUsd = null, LockFacts? lockFacts = null, string? extraLink = null, PerpFacts? perp = null);
    Task SendTestMessageAsync(long chatId, string message);
    Task<object> GetUpdatesAsync();
    bool IsConfigured();
    Task<bool> SendPlainMessageAsync(long chatId, string message, bool markdown = false, string? buttonText = null, string? buttonUrl = null);

    // An X Major Interaction alert to every user who gets them (preference on, not muted), through the same priority queue. Not for the owner.
    Task SendXMajorAlertAsync(XMajorAlert alert);

    // Bot's @username (no leading @), needed client-side for the Telegram Login Widget's
    // "Open @bot" deep link on the manage page's sign-in screen. Cached after first lookup.
    Task<string?> GetBotUsernameAsync();
}
