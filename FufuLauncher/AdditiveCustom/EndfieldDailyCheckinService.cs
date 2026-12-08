using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using FufuLauncher.Contracts.Services;
using FufuLauncher.Messages;

namespace FufuLauncher.AdditiveCustom;

internal sealed class EndfieldDailyCheckinService
{
    private const string Passport = "https://as.hypergryph.com";
    private const string Skland = "https://zonai.skland.com";
    private const string Attendance = "/api/v1/game/endfield/attendance";
    private const string SessionKey = "AdditiveCustom_EndfieldSession";
    private const string LastRunKey = "AdditiveCustom_EndfieldLastAttempt";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly ILocalSettingsService _settings = App.GetService<ILocalSettingsService>();

    public Task SendCodeAsync(string phone) => SendAsync(HttpMethod.Post,
        Passport + "/general/v1/send_phone_code", "status", "发送短信", new { phone, type = 2 });

    public async Task SignInAsync(string phone, string code)
    {
        await Gate.WaitAsync();
        try
        {
            var login = await SendAsync(HttpMethod.Post, Passport + "/user/auth/v2/token_by_phone_code",
                "status", "短信登录", new { phone, code });
            var grant = await SendAsync(HttpMethod.Post, Passport + "/user/oauth2/v2/grant", "status", "森空岛授权",
                new { appCode = "4ca99fa6b56cc2ba", token = Required(login, "token"), type = 0 });
            var credentials = await SendAsync(HttpMethod.Post, Skland + "/web/v1/user/auth/generate_cred_by_code",
                "code", "获取森空岛会话", new { code = Required(grant, "code"), kind = 1 });
            var session = new Session(Required(credentials, "cred"), Required(credentials, "token"));
            await SaveSessionAsync(session);
        }
        finally { Gate.Release(); }
    }

    public async Task RunAsync(bool automatic)
    {
        if (!await Gate.WaitAsync(0)) return;
        try
        {
            var stored = (await _settings.ReadSettingAsync(SessionKey))?.ToString();
            if (string.IsNullOrWhiteSpace(stored))
            {
                if (!automatic) Notify("请先点击「终末地登录」完成短信验证。", NotificationType.Information);
                return;
            }

            string day = ChinaDay(DateTimeOffset.UtcNow);
            if (automatic && (await _settings.ReadSettingAsync(LastRunKey))?.ToString() == day) return;
            var session = JsonSerializer.Deserialize<Session>(ProtectedData.Unprotect(
                Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser)) ?? throw new JsonException();
            JsonElement bindings;
            try
            {
                bindings = await GetBindingsAsync(session);
            }
            catch (ServiceException error) when (error.IsAuthenticationFailure)
            {
                // Retry only this read-only request, never a reward claim.
                try
                {
                    var refreshed = await SendAsync(HttpMethod.Get, Skland + "/web/v1/auth/refresh",
                        "code", "续期森空岛会话", session: session);
                    session = session with { Token = Required(refreshed, "token") };
                    bindings = await GetBindingsAsync(session);
                }
                catch (ServiceException refreshError) when (refreshError.IsAuthenticationFailure)
                {
                    throw new ServiceException("森空岛已拒绝现有会话续期，请在「签到设置 → 终末地登录」重新验证一次。");
                }
                await SaveSessionAsync(session);
            }
            var roles = bindings.GetProperty("list").EnumerateArray()
                .Where(game => game.GetProperty("appCode").GetString() == "endfield")
                .SelectMany(game => game.GetProperty("bindingList").EnumerateArray())
                .Where(binding => binding.TryGetProperty("defaultRole", out var role) && role.ValueKind == JsonValueKind.Object)
                .Select(binding => binding.GetProperty("defaultRole"))
                .Select(role => $"3_{Required(role, "roleId")}_{Required(role, "serverId")}")
                .Distinct().ToArray();
            if (roles.Length == 0)
            {
                Notify("没有可签到的终末地角色，请先在森空岛绑定游戏角色。", NotificationType.Warning);
                return;
            }

            int successful = 0;
            int alreadySigned = 0;
            foreach (var role in roles)
            {
                var status = await SendAsync(HttpMethod.Get, Skland + Attendance, "code", "查询签到状态", session: session, role: role);
                if (HasSignedToday(status, day))
                {
                    alreadySigned++;
                    continue;
                }
                await SendAsync(HttpMethod.Post, Skland + Attendance, "code", "领取签到奖励", session: session, role: role);
                successful++;
            }
            await _settings.SaveSettingAsync(LastRunKey, day);
            Notify($"领取成功 {successful} 个角色，今日已签到 {alreadySigned} 个角色。", NotificationType.Success);
        }
        catch (Exception ex) { Notify(UserMessage(ex), NotificationType.Warning); }
        finally { Gate.Release(); }
    }

    private static Task<JsonElement> GetBindingsAsync(Session session) => SendAsync(HttpMethod.Get,
        Skland + "/api/v1/game/player/binding", "code", "查询绑定角色", session: session);

    private async Task SaveSessionAsync(Session session)
    {
        var encrypted = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(session), null, DataProtectionScope.CurrentUser);
        if (!await _settings.TrySaveSettingAsync(SessionKey, Convert.ToBase64String(encrypted)))
            throw new ServiceException("森空岛会话未能保存到本机，请检查启动器的数据目录后重试。");
    }

    internal static string UserMessage(Exception exception) => exception switch
    {
        ServiceException error => error.Message,
        CryptographicException => "本地登录凭证无法解密，请重新登录。",
        HttpRequestException or OperationCanceledException => "连接鹰角服务失败或超时，请稍后重试。",
        _ => "未能处理鹰角服务响应或本地设置，请稍后重试。"
    };

    private static async Task<JsonElement> SendAsync(HttpMethod method, string url, string resultKey, string operation,
        object? body = null, Session? session = null, string? role = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.UserAgent.ParseAdd("FufuLauncher-EndfieldCheckin/1.0");
        if (body != null) request.Content = JsonContent.Create(body);
        else if (method == HttpMethod.Post) request.Content = new StringContent("", Encoding.UTF8, "application/json");
        if (session != null)
        {
            string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            var headers = new { platform = "3", timestamp, dId = "", vName = "1.0.0" };
            var input = request.RequestUri!.AbsolutePath + timestamp + JsonSerializer.Serialize(headers);
            var hmac = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(session.Token), Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
            var signature = Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes(hmac))).ToLowerInvariant();
            foreach (var item in JsonSerializer.SerializeToElement(headers).EnumerateObject())
                request.Headers.TryAddWithoutValidation(item.Name, item.Value.GetString());
            request.Headers.Add("sign", signature);
            request.Headers.Add("cred", session.Cred);
        }
        if (role != null) request.Headers.Add("sk-game-role", role);

        using var response = await Client.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            throw new ServiceException($"{operation}失败（HTTP {(int)response.StatusCode}）。若需要安全验证，请在森空岛完成。",
                session != null && response.StatusCode == System.Net.HttpStatusCode.Unauthorized);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        var root = json.RootElement;
        var result = root.GetProperty(resultKey).GetInt32();
        if (result != 0)
            throw new ServiceException($"{operation}未完成（鹰角状态码 {result}）。若要求安全验证，请在森空岛完成。",
                session != null && result is 10000 or 10002);
        return root.TryGetProperty("data", out var data) ? data.Clone() : default;
    }

    private static string Required(JsonElement item, string key) => item.GetProperty(key).ToString() is { Length: > 0 } value
        ? value : throw new JsonException();

    private static bool HasSignedToday(JsonElement status, string chinaDay)
    {
        if (status.TryGetProperty("hasToday", out var today) && today.ValueKind == JsonValueKind.True) return true;
        return status.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Array &&
            records.EnumerateArray().Any(record => record.TryGetProperty("ts", out var ts) &&
                long.TryParse(ts.ToString(), out long seconds) && seconds is >= 0 and <= 253402214399 &&
                ChinaDay(DateTimeOffset.FromUnixTimeSeconds(seconds)) == chinaDay);
    }

    private static string ChinaDay(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8))
        .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static void Notify(string message, NotificationType type) => WeakReferenceMessenger.Default.Send(
        new NotificationMessage("终末地签到", message, type, 0));

    private sealed record Session(string Cred, string Token);
    private sealed class ServiceException(string message, bool isAuthenticationFailure = false) : Exception(message)
    {
        public bool IsAuthenticationFailure { get; } = isAuthenticationFailure;
    }
}
