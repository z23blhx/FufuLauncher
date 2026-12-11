using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using FufuLauncher.Contracts.Services;
using FufuLauncher.Messages;
using FufuLauncher.Models;
using FufuLauncher.Services;
using AccountServerType = FufuLauncher.Models.MiHoYo.Identity.ServerType;

namespace FufuLauncher.AdditiveCustom;

/// <summary>Uses upstream's maintained game check-in and cookie refresh services for the active CN account.</summary>
internal sealed class DualGameDailyCheckinService
{
    private const string Title = "原神 + 绝区零签到";
    private const string LastSuccessKey = "AdditiveCustom_DualCheckinLastSuccess";
    private static readonly SemaphoreSlim RunLock = new(1, 1);
    private static readonly HashSet<string> EnabledGames = new(StringComparer.Ordinal) { "hk4e_cn", "nap_cn" };
    private readonly AccountManager _accountManager = App.GetService<AccountManager>();
    private readonly ILocalSettingsService _settings = App.GetService<ILocalSettingsService>();
    private readonly MiyousheGameCheckinService _gameService = App.GetService<MiyousheGameCheckinService>();

    public Task RunAutomaticallyOnceTodayAsync() => RunAsync(true);
    public Task RunManuallyAsync() => RunAsync(false);

    private async Task RunAsync(bool automatic)
    {
        if (!await RunLock.WaitAsync(0)) return;
        try
        {
            var entry = _accountManager.GetActiveAccountEntry();
            if (entry == null)
            {
                if (!automatic) Notify("没有已激活的米游社账号。", NotificationType.Warning);
                return;
            }
            if (entry.Id.StartsWith("os_", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.ServerType, "os", StringComparison.OrdinalIgnoreCase))
            {
                if (!automatic) Notify("此功能仅支持米游社国服账号。", NotificationType.Warning);
                return;
            }
            string day = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            string key = $"{LastSuccessKey}_{entry.Id}";
            if (automatic && (await _settings.ReadSettingAsync(key))?.ToString() == day) return;
            var cookies = await _accountManager.LoadCookiesAsync(entry.Id);
            if (cookies == null || cookies.Count == 0)
            {
                Notify("账号没有有效登录凭证，请在账号管理中登录米游社。", NotificationType.Warning);
                return;
            }

            Notify("正在领取每日奖励…", NotificationType.Information);
            var account = new AccountCredentials
            {
                ConfigPath = entry.Id, Uid = entry.Stuid, Stuid = entry.Stuid,
                Nickname = entry.Nickname ?? "米游社账号", Cookie = JoinCookies(cookies)
            };
            var results = await _gameService.ExecuteAsync(account, await LoadDisabledUidsAsync(),
                () => RefreshCookieAsync(account), enabledGames: EnabledGames);
            bool failed = results.Any(result => result.Success == false);
            bool succeeded = results.Any(result => result.Success == true);
            if (!failed && succeeded) await _settings.SaveSettingAsync(key, day);
            var lines = results.Select(result => $"{result.GameName}：{result.Message}").Distinct().ToList();
            if (lines.Count == 0) lines.Add("未找到可签到的游戏角色。");
            Notify(string.Join("\n", lines), failed ? (succeeded ? NotificationType.Warning : NotificationType.Error)
                : succeeded ? NotificationType.Success : NotificationType.Information);
        }
        catch (Exception)
        {
            Notify("签到服务暂时无法完成请求，请稍后重试。", NotificationType.Warning);
        }
        finally { RunLock.Release(); }
    }

    private async Task<string?> RefreshCookieAsync(AccountCredentials account)
    {
        var current = await _accountManager.LoadCookiesAsync(account.ConfigPath);
        if (current == null || current.Count == 0) return null;
        string currentCookie = JoinCookies(current);
        if (currentCookie != account.Cookie)
        {
            account.Cookie = currentCookie;
            return currentCookie;
        }
        using var refresh = new TokenRefreshService();
        var updated = await refresh.RefreshCookieAsync(current, AccountServerType.Cn, forceRefresh: true);
        if (updated == null) return null;
        if (!await _accountManager.UpdateCookiesAsync(account.ConfigPath, current, updated))
        {
            updated = await _accountManager.LoadCookiesAsync(account.ConfigPath);
            if (updated == null || updated.Count == 0) return null;
        }
        account.Cookie = JoinCookies(updated);
        return account.Cookie;
    }

    private static string JoinCookies(IEnumerable<KeyValuePair<string, string>> cookies) =>
        string.Join("; ", cookies.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));

    private async Task<HashSet<string>> LoadDisabledUidsAsync()
    {
        var stored = await _settings.ReadSettingAsync("CheckinDisabledUids");
        // LocalSettingsService can return an array of JsonElements instead of raw JSON.
        if (stored is IEnumerable<JsonElement> elements)
            return elements.Where(element => element.ValueKind == JsonValueKind.String)
                .Select(element => element.GetString()!).ToHashSet(StringComparer.Ordinal);
        try { return JsonSerializer.Deserialize<HashSet<string>>(stored?.ToString() ?? "[]") ?? new(); }
        catch (JsonException) { return new(); }
    }

    private static void Notify(string message, NotificationType type) =>
        WeakReferenceMessenger.Default.Send(new NotificationMessage(Title, message, type, 0));
}
