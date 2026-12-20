using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using iMag.Helpers;

namespace iMag.Services;

/// <summary>登录方式。</summary>
public enum AccountProvider
{
    /// <summary>iMarth Passport（自建账号：用户名 + 密码）。</summary>
    Passport,
    Microsoft,
    GitHub
}

/// <summary>
/// 本地令牌的可用性。开发者模式的准入要读它：只有「确认有效」或「暂时问不出来（离线）」
/// 两种状态才可能放行，服务器明确拒绝过的一律不放行。
/// </summary>
public enum TokenState
{
    /// <summary>本地没有令牌（未登录 / 已退出 / 令牌被清）。</summary>
    None,
    /// <summary>还没跟服务器确认过，或最近一次校验因网络原因没问出结论。</summary>
    Unknown,
    /// <summary>服务器确认有效。</summary>
    Valid,
    /// <summary>服务器明确拒绝（401 invalid_token，或账号被封禁）。</summary>
    Invalid
}

/// <summary>已登录用户。</summary>
public sealed class AccountUser
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string? Email { get; init; }
    public string? AvatarUrl { get; init; }
    public AccountProvider Provider { get; init; }

    /// <summary>是否是管理员（管理员可接收普通用户私信，也可以给任意用户发消息）。</summary>
    public bool IsAdmin { get; init; }

    /// <summary>
    /// 是否被后台授权可以自行打开「开发人员模式」（显示未完成的功能）。
    /// 未授权时设置页里的开发者开关不可用。
    /// </summary>
    public bool CanDeveloper { get; init; }

    public string Bio { get; init; } = "";
    public string Title { get; init; } = "";
    public string TitleColor { get; init; } = "gold";
    public bool HasTitle => !string.IsNullOrWhiteSpace(Title);

    public int Exp { get; init; }
    public int Level => Exp / 100 + 1;
    /// <summary>当前等级已获得的经验（用于进度条）。</summary>
    public int ExpInLevel => Exp % 100;

    public string ProviderText => Provider switch
    {
        AccountProvider.Microsoft => "Microsoft 账户",
        AccountProvider.GitHub => "GitHub",
        _ => "iMarth Passport"
    };
}

/// <summary>账号档案（账户主页用）。既用于本人，也用于「查看别人的主页」。</summary>
public sealed class AccountProfile
{
    public string UserName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public int Exp { get; init; }
    public int Level { get; init; }
    public int Devices { get; init; }
    /// <summary>累计连接次数（服务器对 user_devices.connect_count 求和）。</summary>
    public int Connects { get; init; }
    public int Rank { get; init; }
    public string Bio { get; init; } = "";
    public string Title { get; init; } = "";
    public string TitleColor { get; init; } = "gold";
    public bool HasTitle => !string.IsNullOrWhiteSpace(Title);

    /// <summary>注册时间（服务器原样返回的字符串，可能为空）。</summary>
    public string CreatedAt { get; init; } = "";

    /// <summary>已加入天数（服务器计算；缺失时由 CreatedAt 本地推算）。</summary>
    public int JoinedDays { get; init; }

    /// <summary>是否允许对外展示自己的设备（本人档案里才有意义）。</summary>
    public bool DevicePublic { get; init; } = true;

    /// <summary>是否是自己的主页（false = 正在看别人的）。</summary>
    public bool IsSelf { get; init; }

    /// <summary>对方是否为管理员（主页与其他用户一致，按对方的隐私设置展示设备）。</summary>
    public bool IsAdmin { get; init; }

    /// <summary>后台是否允许该用户自行打开「开发人员模式」（只看自己的档案时才有意义）。</summary>
    public bool CanDeveloper { get; init; }

    /// <summary>头像地址（服务器返回的文件名，由客户端拼成完整 URL）。</summary>
    public string AvatarUrl { get; init; } = "";

    /// <summary>最后活跃时间（服务器原样返回；好友之间可见）。</summary>
    public string LastActive { get; init; } = "";

    /// <summary>最后活跃的 Unix 秒级时间戳（服务器返回；0 = 没有）。优先于字符串。</summary>
    public long LastActiveTs { get; init; }

    /// <summary>查看他人主页时，服务器告知的双方好友关系：friends / pending_out / pending_in / blocked / blocked_by / none。</summary>
    public string FriendStatus { get; init; } = "none";

    /// <summary>对方是否允许接收好友申请（看别人主页时才有意义）。</summary>
    public bool AllowFriendRequests { get; init; } = true;

    /// <summary>「2024-05-12 加入 · 已加入 iMag 128 天」这行文案。</summary>
    public string JoinedText
    {
        get
        {
            var date = FormatDate(CreatedAt);
            int days = JoinedDays > 0 ? JoinedDays : EstimateDays(CreatedAt);
            if (date.Length == 0 && days <= 0) return "";
            if (date.Length == 0) return $"已加入 iMag {days} 天";
            if (days <= 0) return $"{date} 加入";
            return $"{date} 加入 | 已加入 iMag {days} 天";
        }
    }

    private static string FormatDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (DateTime.TryParse(raw, out var dt)) return dt.ToString("yyyy-MM-dd");
        return "";
    }

    private static int EstimateDays(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        if (!DateTime.TryParse(raw, out var dt)) return 0;
        return Math.Max(1, (int)Math.Floor((DateTime.Now - dt).TotalDays) + 1);
    }

    /// <summary>事件 → (次数, 累计经验)。</summary>
    public Dictionary<string, (int Times, int Total)> Breakdown { get; } = new();

    /// <summary>连接过至少 3 次的设备。</summary>
    public List<MyDevice> MyDevices { get; } = new();
}

/// <summary>搜索结果里的一个用户。</summary>
public sealed class UserSearchEntry
{
    public string UserName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public int Exp { get; init; }
    public int Level { get; init; }
    public string Bio { get; init; } = "";
    public string Title { get; init; } = "";
    public string TitleColor { get; init; } = "gold";

    public string SubText => $"@{UserName} | Lv.{Level}　{Exp} EXP";
}

/// <summary>「我的设备」里的一台设备（连接过至少 3 次）。</summary>
public sealed class MyDevice
{
    public string Udid { get; init; } = "";
    public string? Serial { get; init; }
    public string? IosVersion { get; init; }
    public string? ProductType { get; init; }
    public int ConnectCount { get; init; }
    public string? Ecid { get; init; }
    /// <summary>存储容量（例如 16 GB / 128 GB / 1 TB）。</summary>
    public string? Capacity { get; init; }
    public string? FirstSeen { get; init; }
    public string? LastSeen { get; init; }

    /// <summary>是否已设为「不对外展示」（自己仍然看得到，别人看不到这一台）。</summary>
    public bool Hidden { get; init; }

    /// <summary>机型名（内置表查不到就退回 ProductType）。</summary>
    public string ModelName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ProductType)) return "iOS 设备";
            var name = DeviceModelMap.Resolve(ProductType).Name;
            return string.IsNullOrWhiteSpace(name) || name == ProductType ? ProductType! : name;
        }
    }

    /// <summary>序列号脱敏：只显示后 4 位。</summary>
    public string SerialMasked => string.IsNullOrWhiteSpace(Serial)
        ? "—"
        : Serial!.Length <= 4 ? Serial : "****" + Serial[^4..];

    public string Summary => $"iOS {IosVersion ?? "未知"} | 连接 {ConnectCount} 次";
}

/// <summary>云验机记录（账号主页「云验机」栏展示）。</summary>
public sealed class CloudCheckRecord
{
    public string Code { get; init; } = "";
    public string Summary { get; init; } = "";
    /// <summary>产品类型（如 iPhone15,3），分享图取设备渲染图用。</summary>
    public string ProductType { get; init; } = "";
    /// <summary>上传时记录的机型名（如 iPhone 14 Pro）。</summary>
    public string Model { get; init; } = "";
    public int ImageCount { get; init; }
    public long CreatedAt { get; init; }
    public long ExpiresAt { get; init; }
    public int RemainingSeconds { get; init; }

    public string CreatedText => CreatedAt > 0
        ? DateTimeOffset.FromUnixTimeSeconds(CreatedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        : "—";

    public string ImageText => ImageCount > 0 ? $"{ImageCount} 张图" : "无图片";

    /// <summary>剩余可见时间，按天/小时/分钟取最合适的一档。</summary>
    public string RemainingText
    {
        get
        {
            int s = RemainingSeconds;
            if (s <= 0) return "已过期";
            if (s >= 86400) return $"剩余 {s / 86400} 天 {s % 86400 / 3600} 小时";
            if (s >= 3600) return $"剩余 {s / 3600} 小时 {s % 3600 / 60} 分钟";
            return $"剩余 {Math.Max(1, s / 60)} 分钟";
        }
    }
}

/// <summary>排行榜一项。</summary>
public sealed class LeaderboardEntry
{
    public int Rank { get; init; }
    public string UserName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public int Exp { get; init; }
    public int Level { get; init; }
    public string Title { get; init; } = "";
    public string TitleColor { get; init; } = "gold";
}

/// <summary>忘记密码时待验证的一台设备（只给 iOS 版本，序列号由用户填）。</summary>
public sealed class ForgotDevice
{
    public int Index { get; init; }
    public string IosVersion { get; init; } = "";
}

/// <summary>好友关系里的一方（用于「我的好友」列表）。</summary>
public sealed class FriendItem
{
    public string UserName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string AvatarUrl { get; init; } = "";
    /// <summary>对方在我视角下的最后活跃时间（服务器原样返回的字符串，可能为空）。</summary>
    public string LastActive { get; init; } = "";

    /// <summary>最后活跃的 Unix 秒级时间戳（服务器返回；0 = 没有）。优先于字符串。</summary>
    public long LastActiveTs { get; init; }
    /// <summary>加为好友的时间（服务器原样返回）。</summary>
    public string FriendSince { get; init; } = "";

    /// <summary>是否为管理员。管理员默认是每个人的好友（由客户端在好友列表里合并进来），
    /// 行内只提供「联系」入口，不允许「删除好友」。</summary>
    public bool IsAdmin { get; init; }

    /// <summary>最近一分钟内活跃过即视为「在线」。</summary>
    public bool IsOnline => Helpers.Presence.Describe(LastActive, LastActiveTs).Online;

    public string SubText => Helpers.Presence.Text(LastActive, LastActiveTs);

    /// <summary>
    /// 「最后活跃」的统一文案：直接交给 <see cref="Helpers.Presence"/>，
    /// 好友列表 / 好友主页 / 消息页共用同一套判断，不会再出现同一个时间点显示两种说法。
    /// </summary>
    public static string PresenceText(string? raw, long timestamp = 0)
        => Helpers.Presence.Text(raw, timestamp);
}

/// <summary>我收到的好友申请。</summary>
public sealed class FriendRequestItem
{
    public int Id { get; init; }
    public string UserName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string AvatarUrl { get; init; } = "";
    public string Message { get; init; } = "";
    public string CreatedAt { get; init; } = "";
}

/// <summary>一条通知（好友申请 / 申请结果等）。</summary>
public sealed class AppNotification
{
    public int Id { get; init; }
    public string Type { get; init; } = "";
    public bool Read { get; init; }
    public string CreatedAt { get; init; } = "";
    public Dictionary<string, JsonElement> Payload { get; init; } = new();

    public string Title => Type switch
    {
        "friend_request" => L.T("Friends.Note.Request", "新的好友申请", "New friend request"),
        "friend_accepted" => L.T("Friends.Note.Accepted", "好友申请已通过", "Friend request accepted"),
        _ => L.T("Friends.Note.Generic", "通知", "Notification"),
    };
}

internal static class FriendHelpers
{
    public static string FriendlyAgo(string raw)
    {
        if (!DateTime.TryParse(raw, out var dt)) return "";
        var diff = DateTime.Now - dt;
        if (diff.TotalMinutes < 1) return L.T("Common.Time.JustNow", "刚刚", "Just now");
        if (diff.TotalMinutes < 60) return L.F("Common.Time.MinutesAgo", "{0} 分钟前", "{0} min ago", (int)diff.TotalMinutes);
        if (diff.TotalHours < 24) return L.F("Common.Time.HoursAgo", "{0} 小时前", "{0} hr ago", (int)diff.TotalHours);
        if (diff.TotalDays < 30) return L.F("Common.Time.DaysAgo", "{0} 天前", "{0} days ago", (int)diff.TotalDays);
        return dt.ToString("yyyy-MM-dd");
    }
}

/// <summary>
/// OAuth 客户端配置。
///
/// ★ 正式开发时把这里换成真实的 Client ID（以及需要的话 Tenant），
///   并在这两个平台的后台把回调地址登记为：
///      http://127.0.0.1/{任意端口}/callback/
///   （Microsoft 支持「移动和桌面应用程序」平台，可勾选 http://localhost 回环；
///     GitHub 走 Device Flow，不需要回调地址。）
/// 留空时登录入口会提示「尚未配置」，不会误触发浏览器跳转。
/// </summary>
public static class OAuthConfig
{
    /// <summary>Microsoft Entra 应用（客户端）ID。填 "common" 租户即可支持个人账号。</summary>
    public const string MicrosoftClientId = "";
    public const string MicrosoftTenant = "common";

    /// <summary>GitHub OAuth App 的 Client ID（Device Flow 不需要 Client Secret）。</summary>
    public const string GitHubClientId = "";
}

/// <summary>
/// 账号服务：登录状态 + 令牌存储 + 三种登录方式的实现骨架。
///
/// 已实现（填好 Client ID 即可直接用）：
/// - Microsoft：授权码 + PKCE + 本地回环接收（最标准的桌面流）
/// - GitHub：Device Flow（显示一次性代码，用户到 github.com/login/device 输入）
/// - iMarth Passport：用户名/密码走自建服务器 /api/auth/login
///
/// 令牌用 Windows 的 PasswordVault 保存（比写 LocalSettings 明文安全）。
/// 刷新令牌（refresh_token）已一并保存，自动续期留待后续实现，见 TODO。
/// </summary>
public sealed class AccountService : INotifyPropertyChanged
{
    public static AccountService Instance { get; } = new();

    private const string VaultResource = "iMag.Account";

    private const string SnapshotKey = "AccountSnapshot";
    private bool _inited;

    private AccountUser? _user;
    public AccountUser? CurrentUser => _user;

    public bool IsSignedIn => _user != null;

    private TokenState _tokenState = TokenState.None;

    /// <summary>本地令牌的可用性（由 /api/auth?action=me 的校验结果维护）。</summary>
    public TokenState TokenState => _tokenState;

    /// <summary>令牌可用性变化（校验成功 / 被拒 / 退出登录）。</summary>
    public event Action? TokenStateChanged;

    private void SetTokenState(TokenState state)
    {
        if (_tokenState == state) return;
        _tokenState = state;
        try { TokenStateChanged?.Invoke(); }
        catch (Exception ex) { DiagTracer.Trace("Account", "令牌状态通知失败: " + ex.Message); }
    }

    /// <summary>账号是否被远端封禁（在线功能全部停用，但保留身份用于「已封禁」页展示）。</summary>
    public bool IsBanned => OnlineGate.Banned;

    /// <summary>标题栏显示用：未登录时显示占位名。</summary>
    public string DisplayName => _user?.DisplayName ?? "iMarth Passport";
    public string Subtitle => _user == null ? "未登录" : _user.ProviderText;

    /// <summary>登录状态变化（登录 / 退出）。</summary>
    public event Action? Changed;

    /// <summary>GitHub Device Flow 需要把一次性代码展示给用户。</summary>
    public Action<string, string>? DeviceCodePrompt { get; set; }

    private static readonly HttpClient Http = CreateHttp();

    /// <summary>账号接口用的 HttpClient：所有请求都带客户端版本头（服务端据此记录用户版本）。</summary>
    private static HttpClient CreateHttp()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        ClientInfo.Apply(c);
        return c;
    }

    public bool IsProviderConfigured(AccountProvider provider) => provider switch
    {
        AccountProvider.Microsoft => !string.IsNullOrWhiteSpace(OAuthConfig.MicrosoftClientId),
        AccountProvider.GitHub => !string.IsNullOrWhiteSpace(OAuthConfig.GitHubClientId),
        _ => !string.IsNullOrWhiteSpace(AppSettings.Instance.ApiBaseUrl)
    };

    // ---- 启动恢复 ----

    /// <summary>
    /// 启动时调用：从 PasswordVault 取 token、从 LocalSettings 恢复上次的用户快照，
    /// 然后异步向服务器校验账号状态（后台轮询不擅自登出，网络异常保留登录态）。
    /// </summary>
    public void Init()
    {
        if (_inited) return;
        _inited = true;

        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            var snapshot = LoadSnapshot();

            // 有令牌先记成「未确认」：离线时也能按上次的后台授权继续用开发者模式，
            // 等 /me 回来再纠正（成功 → Valid，401 → Invalid）。
            SetTokenState(string.IsNullOrWhiteSpace(token) ? TokenState.None : TokenState.Unknown);

            if (snapshot != null && (!string.IsNullOrWhiteSpace(token) || OnlineGate.Banned))
                // 封禁态即使 token 丢了也要保留身份：封禁页要展示账号信息，
                // 「申诉」还要靠它带 username 给服务端做兜底鉴权。
                SetUser(snapshot, persist: false);
            else if (snapshot != null)
                SaveSnapshot(null);                     // 未封禁且 token 没了，快照也清掉
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "恢复登录态失败: " + ex.Message); }

        // 政策更新后还没确认：不发起任何网络请求（确认页承诺「确认前不联网」）。
        // 确认通过后由 MainWindow 调 RevalidateAsync 补上这一次校验。
        if (PolicyConsent.Blocking)
        {
            DiagTracer.Trace("Account", "政策待确认：暂缓 /me 校验");
            return;
        }

        _ = ValidateTokenAsync();
    }

    /// <summary>向服务器确认 token 仍然有效，并顺手刷新昵称 / 头衔 / 经验。</summary>
    private async Task ValidateTokenAsync()
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token))
            {
                // 令牌没了：不存在「离线也算有效」的余地
                SetTokenState(TokenState.None);
                return;
            }
            if (string.IsNullOrWhiteSpace(ApiRoot)) { MarkTokenUnknown(); return; }

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            ClientInfo.Apply(client);
            var url = $"{ApiRoot}/api/auth?action=me&token={Uri.EscapeDataString(token)}";
            using var resp = await client.GetAsync(url).ConfigureAwait(true);
            var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(true);

            // ★ 远端封禁：服务端统一回 403 account_disabled。这是「状态检查」入口，
            //   故意不走 OnlineGate 拦截，否则解封后永远没法恢复。
            if (OnlineGate.DetectBan(resp.StatusCode, json))
            {
                SetTokenState(TokenState.Invalid);   // 封禁账号不保留开发者模式
                return;
            }

            if ((int)resp.StatusCode == 401)
            {
                // ★ 绝不能在这里 SignOut()：旧版后台禁用账号时会删掉 user_sessions，
                //   于是 /me 也会回 401 invalid_token。若在后台轮询里把 vault 的 token
                //   清掉，用户点「向管理员申诉」就必然提示「登录状态已失效」。
                //   本方法只是「状态检查」，不该擅自销毁用户凭据；退出登录只由用户
                //   主动点击或登录接口处理。保留身份与 token，让申诉入口始终可用。
                //
                //   但令牌确实已经不被服务器接受了：记成 Invalid，开发者模式据此收回
                //   （申诉入口不受影响，那里只是拿 token 做兜底鉴权）。
                DiagTracer.Trace("Account", "/me 返回 401：保留本地 token，但标记为已失效");
                SetTokenState(TokenState.Invalid);
                return;
            }
            if (!resp.IsSuccessStatusCode) { MarkTokenUnknown(); return; }   // 服务器异常：按离线处理

            // 管理员已解封：清掉本地封禁态，界面会自动回到正常账户页
            if (OnlineGate.Banned) OnlineGate.SetBanned(false);

            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("username", out _)) return;

            SetTokenState(TokenState.Valid);
            SetUser(new AccountUser
            {
                Id = Str(r, "username"),   // 用户 ID，与主页 @ 显示保持一致
                DisplayName = Str(r, "displayName"),
                Email = Str(r, "email"),
                Exp = Int(r, "exp"),
                Bio = Str(r, "bio"),
                Title = Str(r, "title"),
                TitleColor = Str(r, "titleColor") is { Length: > 0 } tc ? tc : "gold",
                AvatarUrl = AvatarFullUrl(Str(r, "avatar")),
                Provider = AccountProvider.Passport,
                IsAdmin = Bool(r, "isAdmin", false),
                CanDeveloper = Bool(r, "canDeveloper", false)
            });
        }
        catch (Exception ex)
        {
            // 网络不通 / 超时：保持「未确认」，离线时仍按上次的授权放行开发者模式；
            // 但已经被服务器明确拒绝过的不要被一次网络抖动改回来。
            MarkTokenUnknown();
            DiagTracer.Trace("Account", "校验登录态失败（保留本地状态）: " + ex.Message);
        }
    }

    /// <summary>把令牌状态降级成「未确认」；已判定的 Invalid 不回退。</summary>
    private void MarkTokenUnknown()
    {
        if (_tokenState == TokenState.Invalid) return;
        SetTokenState(_tokenState == TokenState.None ? TokenState.None : TokenState.Unknown);
    }

    private void SaveSnapshot(AccountUser? u)
    {
        try
        {
            var c = Windows.Storage.ApplicationData.Current?.LocalSettings?
                .CreateContainer("iMag", Windows.Storage.ApplicationDataCreateDisposition.Always);
            if (c == null) return;

            if (u == null) { c.Values.Remove(SnapshotKey); return; }

            c.Values[SnapshotKey] = JsonSerializer.Serialize(new
            {
                id = u.Id,
                displayName = u.DisplayName,
                email = u.Email,
                avatar = u.AvatarUrl,
                exp = u.Exp,
                bio = u.Bio,
                title = u.Title,
                titleColor = u.TitleColor,
                provider = (int)u.Provider,
                // 开发者权限要随着快照一起缓存：启动时先按上次的授权决定是否保留开发者模式，
                // 等 /me 校验回来再以服务器为准（否则每次启动都会被误判成「无权限」而关掉）。
                canDeveloper = u.CanDeveloper,
                isAdmin = u.IsAdmin
            });
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "保存账号快照失败: " + ex.Message); }
    }

    private AccountUser? LoadSnapshot()
    {
        try
        {
            var c = Windows.Storage.ApplicationData.Current?.LocalSettings?
                .CreateContainer("iMag", Windows.Storage.ApplicationDataCreateDisposition.Always);
            if (c?.Values.TryGetValue(SnapshotKey, out var raw) != true || raw is not string json) return null;

            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var name = Str(r, "displayName");
            if (string.IsNullOrWhiteSpace(name)) return null;

            return new AccountUser
            {
                Id = Str(r, "id"),
                DisplayName = name,
                Email = Str(r, "email"),
                AvatarUrl = Str(r, "avatar"),
                Exp = Int(r, "exp"),
                Bio = Str(r, "bio"),
                Title = Str(r, "title"),
                TitleColor = Str(r, "titleColor") is { Length: > 0 } tc ? tc : "gold",
                Provider = (AccountProvider)Int(r, "provider"),
                CanDeveloper = Bool(r, "canDeveloper", false),
                IsAdmin = Bool(r, "isAdmin", false)
            };
        }
        catch { return null; }
    }

    // ---- 登录入口 ----

    /// <summary>
    /// 走对应方式登录。返回 null 表示失败 / 取消；失败原因通过 <paramref name="error"/> 带回。
    /// 必须在 UI 线程调用（会拉起浏览器 / 弹窗）。
    /// </summary>
    public async Task<AccountUser?> SignInAsync(AccountProvider provider, Action<string>? error = null,
        CancellationToken ct = default)
    {
        if (!IsProviderConfigured(provider))
        {
            error?.Invoke(NotConfiguredMessage(provider));
            return null;
        }

        try
        {
            var user = provider switch
            {
                AccountProvider.Microsoft => await SignInMicrosoftAsync(ct).ConfigureAwait(true),
                AccountProvider.GitHub => await SignInGitHubAsync(ct).ConfigureAwait(true),
                _ => await SignInPassportAsync(ct).ConfigureAwait(true)
            };
            return user;
        }
        catch (Exception ex)
        {
            error?.Invoke("登录失败：" + ex.Message);
            DiagTracer.Trace("Account", $"{provider} 登录失败: {ex}");
            return null;
        }
    }

    private static string NotConfiguredMessage(AccountProvider p) => p switch
    {
        AccountProvider.Microsoft =>
            "尚未配置 Microsoft 应用 ID。\n\n请在 OAuthConfig.MicrosoftClientId 填入 Entra 应用的客户端 ID，" +
            "并在应用平台里登记回环地址。",
        AccountProvider.GitHub =>
            "尚未配置 GitHub Client ID。\n\n请在 OAuthConfig.GitHubClientId 填入 GitHub OAuth App 的 Client ID。",
        _ =>
            "尚未配置服务器地址。\n\n请先在\"设置 → 检测更新 → 服务器地址\"里填 iMag 服务端地址，" +
            "Passport 账号的登录/注册会走 /api/auth/*。"
    };

    // ---- Microsoft：授权码 + PKCE + 回环 ----

    private async Task<AccountUser?> SignInMicrosoftAsync(CancellationToken ct)
    {
        await using var server = new LoopbackOAuthServer();

        var verifier = CreateCodeVerifier();
        var challenge = CreateCodeChallenge(verifier);
        var state = Guid.NewGuid().ToString("N");

        var authorize =
            $"https://login.microsoftonline.com/{OAuthConfig.MicrosoftTenant}/oauth2/v2.0/authorize" +
            $"?client_id={Uri.EscapeDataString(OAuthConfig.MicrosoftClientId)}" +
            "&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(server.RedirectUri)}" +
            "&response_mode=query" +
            "&scope=" + Uri.EscapeDataString("openid profile email User.Read offline_access") +
            $"&state={state}" +
            $"&code_challenge={challenge}&code_challenge_method=S256";

        if (!await Windows.System.Launcher.LaunchUriAsync(new Uri(authorize)))
            throw new InvalidOperationException("无法打开浏览器，请检查系统默认浏览器设置。");

        var code = await server.WaitForCodeAsync(TimeSpan.FromMinutes(3), ct);
        if (string.IsNullOrEmpty(code)) return null;      // 超时 / 用户取消

        // 用授权码换令牌
        var tokenUrl = $"https://login.microsoftonline.com/{OAuthConfig.MicrosoftTenant}/oauth2/v2.0/token";
        var form = new Dictionary<string, string>
        {
            ["client_id"] = OAuthConfig.MicrosoftClientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = server.RedirectUri,
            ["code_verifier"] = verifier,
            ["scope"] = "openid profile email User.Read offline_access"
        };

        using var resp = await Http.PostAsync(tokenUrl, new FormUrlEncodedContent(form), ct).ConfigureAwait(true);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException("换取令牌失败：" + json);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var accessToken = Str(root, "access_token");
        var refreshToken = Str(root, "refresh_token");
        if (string.IsNullOrEmpty(accessToken)) throw new InvalidOperationException("令牌响应缺少 access_token");

        // 取用户资料
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://graph.microsoft.com/v1.0/me");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        using var meResp = await Http.SendAsync(req, ct).ConfigureAwait(true);
        var meJson = await meResp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        if (!meResp.IsSuccessStatusCode) throw new InvalidOperationException("获取用户信息失败：" + meJson);

        using var meDoc = JsonDocument.Parse(meJson);
        var me = meDoc.RootElement;

        var user = new AccountUser
        {
            Id = Str(me, "id"),
            DisplayName = Str(me, "displayName") is { Length: > 0 } dn ? dn : Str(me, "userPrincipalName"),
            Email = Str(me, "mail") is { Length: > 0 } mail ? mail : Str(me, "userPrincipalName"),
            Provider = AccountProvider.Microsoft
        };

        SaveTokens(AccountProvider.Microsoft, accessToken, refreshToken);
        SetUser(user);
        return user;
    }

    // ---- GitHub：Device Flow ----

    private async Task<AccountUser?> SignInGitHubAsync(CancellationToken ct)
    {
        // 1) 申请设备码
        var form = new Dictionary<string, string>
        {
            ["client_id"] = OAuthConfig.GitHubClientId,
            ["scope"] = "read:user user:email"
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/device/code")
        {
            Content = new FormUrlEncodedContent(form)
        };
        req.Headers.Accept.ParseAdd("application/json");

        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(true);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var deviceCode = Str(root, "device_code");
        var userCode = Str(root, "user_code");
        var verifyUri = Str(root, "verification_uri");
        int interval = root.TryGetProperty("interval", out var iv) && iv.TryGetInt32(out var i) ? i : 5;
        int expiresIn = root.TryGetProperty("expires_in", out var ex) && ex.TryGetInt32(out var e) ? e : 900;

        if (string.IsNullOrEmpty(deviceCode) || string.IsNullOrEmpty(userCode))
            throw new InvalidOperationException("设备码申请失败：" + json);

        // 2) 让用户去输入
        DeviceCodePrompt?.Invoke(userCode, verifyUri);
        try { await Windows.System.Launcher.LaunchUriAsync(new Uri(verifyUri)).AsTask(ct); } catch { }

        // 3) 轮询令牌
        var deadline = DateTime.UtcNow.AddSeconds(expiresIn);
        string? accessToken = null;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, interval)), ct).ConfigureAwait(true);

            var pollForm = new Dictionary<string, string>
            {
                ["client_id"] = OAuthConfig.GitHubClientId,
                ["device_code"] = deviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            };
            using var pollReq = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/oauth/access_token")
            {
                Content = new FormUrlEncodedContent(pollForm)
            };
            pollReq.Headers.Accept.ParseAdd("application/json");

            using var pollResp = await Http.SendAsync(pollReq, ct).ConfigureAwait(true);
            var pollJson = await pollResp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
            using var pollDoc = JsonDocument.Parse(pollJson);
            var pr = pollDoc.RootElement;

            var token = Str(pr, "access_token");
            if (!string.IsNullOrEmpty(token)) { accessToken = token; break; }

            var err = Str(pr, "error");
            if (err == "authorization_pending") continue;
            if (err == "slow_down") { interval += 5; continue; }
            if (err == "expired_token") throw new InvalidOperationException("设备码已过期，请重新登录。");
            if (err == "access_denied") return null;   // 用户拒绝
            if (!string.IsNullOrEmpty(err)) throw new InvalidOperationException("GitHub 返回：" + err);
        }

        if (string.IsNullOrEmpty(accessToken)) return null;

        // 4) 取用户资料
        using var meReq = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user");
        meReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        meReq.Headers.UserAgent.ParseAdd("iMag");
        using var meResp = await Http.SendAsync(meReq, ct).ConfigureAwait(true);
        var meJson = await meResp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        if (!meResp.IsSuccessStatusCode) throw new InvalidOperationException("获取 GitHub 用户失败：" + meJson);

        using var meDoc = JsonDocument.Parse(meJson);
        var me = meDoc.RootElement;

        var user = new AccountUser
        {
            Id = Str(me, "id") is { Length: > 0 } gid ? gid : Str(me, "login"),
            DisplayName = Str(me, "name") is { Length: > 0 } nm ? nm : Str(me, "login"),
            Email = Str(me, "email"),
            AvatarUrl = Str(me, "avatar_url"),
            Provider = AccountProvider.GitHub
        };

        SaveTokens(AccountProvider.GitHub, accessToken, null);
        SetUser(user);
        return user;
    }

    // ---- iMarth Passport：自建服务器 ----

    /// <summary>
    /// 账号密码登录（POST /api/auth）。loginId 可以是邮箱、用户名或用户 ID，
    /// 服务端按「用户 ID → 邮箱 → 用户名」的顺序匹配。
    /// </summary>
    public async Task<(bool Ok, string Message)> SignInPassportAsync(string loginId, string password,
        CancellationToken ct = default)
    {
        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (false, "尚未配置服务器地址。");

        try
        {
            // login 是新字段；仍同时传 username 以兼容只认旧字段的服务端。
            var payload = JsonSerializer.Serialize(new
            {
                action = "login",
                login = loginId,
                username = loginId,
                password
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync($"{baseUrl}/api/auth", content, ct).ConfigureAwait(true);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);

            if (!resp.IsSuccessStatusCode)
            {
                // 被封禁账号登录时服务端回 403：立刻进入全局封禁态，不能只显示一行错误。
                OnlineGate.DetectBan(resp.StatusCode, json);
                return (false, OnlineGate.Banned ? OnlineGate.BlockedMessage : ErrorMessage(json, "登录失败"));
            }

            // 登录成功 = 账号状态正常（管理员已解封 / 换了别的账号）
            if (OnlineGate.Banned) OnlineGate.SetBanned(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var token = Str(root, "token");
            if (string.IsNullOrEmpty(token)) return (false, "登录失败：服务器未返回 token");
            var name = Str(root, "displayName") is { Length: > 0 } n ? n : loginId;

            var user = new AccountUser
            {
                // Id 一律存「用户 ID」(users.username)，不要存服务端数字主键：
                // 主页 / 设置页 / 封禁页都用 "@" + Id，必须与主页 @ 后面的内容一致。
                Id = Str(root, "username") is { Length: > 0 } uid ? uid : loginId,
                DisplayName = name,
                Email = Str(root, "email"),
                Exp = Int(root, "exp"),
                Bio = Str(root, "bio"),
                Title = Str(root, "title"),
                TitleColor = Str(root, "titleColor") is { Length: > 0 } tc ? tc : "gold",
                AvatarUrl = AvatarFullUrl(Str(root, "avatar")),
                Provider = AccountProvider.Passport,
                IsAdmin = Bool(root, "isAdmin", false),
                CanDeveloper = Bool(root, "canDeveloper", false)
            };

            SaveTokens(AccountProvider.Passport, token, null);
            // 刚拿到的令牌：登录接口已经验证过账号状态，直接记成有效，
            // 否则开发者模式要等下一次 /me 校验才放行。
            SetTokenState(TokenState.Valid);
            SetUser(user);
            return (true, "登录成功");
        }
        catch (Exception ex) { return (false, "登录失败：" + ex.Message); }
    }

    private Task<AccountUser?> SignInPassportAsync(CancellationToken ct)
        => throw new InvalidOperationException("Passport 登录需要用户名与密码，请使用 SignInPassportAsync。");

    /// <summary>
    /// 注册（服务端接口：POST /api/auth，action=register）。
    /// userId 是登录名 / 主页 @ 显示的用户 ID（注册后锁定）；displayName 是可自助修改的用户名。
    /// 二者分别落到 users.username 与 users.display_name。
    /// </summary>
    public async Task<(bool Ok, string Message)> RegisterPassportAsync(
        string userId, string displayName, string password, string? email,
        CancellationToken ct = default)
    {
        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl)) return (false, "尚未配置服务器地址。");

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                action = "register",
                username = userId,
                displayName,
                password,
                email
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync($"{baseUrl}/api/auth", content, ct).ConfigureAwait(true);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
            return resp.IsSuccessStatusCode ? (true, "注册成功，请登录") : (false, ErrorMessage(json, "注册失败"));
        }
        catch (Exception ex) { return (false, "注册失败：" + ex.Message); }
    }

    // ---- 状态 ----

    public void SignOut()
    {
        // 尽力通知服务器作废 token（失败也不影响本地退出）
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
            if (!string.IsNullOrEmpty(token) && !string.IsNullOrWhiteSpace(baseUrl))
            {
                var payload = JsonSerializer.Serialize(new { action = "logout", token });
                // 同样不能直接 `_ = Http.PostAsync(...)`：没人观察的 Task 一出异常
                // 就成了终结器线程上的未观察异常。发后不管的请求统一走这里兜住。
                _ = FireAndForgetAsync($"{baseUrl}/api/auth", payload);
            }
        }
        catch { }

        try
        {
            var vault = new Windows.Security.Credentials.PasswordVault();
            foreach (var c in vault.RetrieveAll())
                if (c.Resource == VaultResource) vault.Remove(c);
        }
        catch { }
        SetTokenState(TokenState.None);
        SetUser(null);

        // 主动退出时解除封禁标记。放在 SetUser(null) 之后：MainWindow 收到
        // OnlineGate.Changed 时会重新导航账户标签，此时必须已经是「未登录」才能落到登录页。
        // 若账号仍被封禁，下次登录 / 校验会立刻再次把状态置回来。
        if (OnlineGate.Banned) OnlineGate.SetBanned(false);
    }

    private void SetUser(AccountUser? user, bool persist = true)
    {
        _user = user;
        if (persist) SaveSnapshot(user);
        OnChanged(nameof(CurrentUser));
        OnChanged(nameof(IsSignedIn));
        OnChanged(nameof(DisplayName));
        OnChanged(nameof(Subtitle));
        Changed?.Invoke();
    }

    /// <summary>
    /// 把服务器刚返回的「开发者权限」写回当前登录用户（不重新登录），
    /// 让设置页的准入判断立刻与服务器一致（管理员刚在后台授权时用得上）。
    /// </summary>
    public void ApplyDeveloperPermission(bool canDeveloper)
    {
        var u = _user;
        if (u == null || u.CanDeveloper == canDeveloper) return;
        SetUser(new AccountUser
        {
            Id = u.Id,
            DisplayName = u.DisplayName,
            Email = u.Email,
            AvatarUrl = u.AvatarUrl,
            Provider = u.Provider,
            IsAdmin = u.IsAdmin,
            CanDeveloper = canDeveloper,
            Bio = u.Bio,
            Title = u.Title,
            TitleColor = u.TitleColor,
            Exp = u.Exp
        });
    }

    // ---- 令牌存储 ----

    private static void SaveTokens(AccountProvider provider, string? access, string? refresh)
    {
        try
        {
            var vault = new Windows.Security.Credentials.PasswordVault();
            var key = provider.ToString();
            try
            {
                var old = vault.Retrieve(VaultResource, key);
                if (old != null) vault.Remove(old);
            }
            catch { /* 不存在 */ }

            var blob = (access ?? "") + "|" + (refresh ?? "");
            if (blob.Length > 1) vault.Add(new Windows.Security.Credentials.PasswordCredential(VaultResource, key, blob));
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "保存令牌失败: " + ex.Message); }
    }

    /// <summary>取已保存的访问令牌（暂无自动刷新，TODO：用 refresh_token 续期）。</summary>
    public string? GetAccessToken(AccountProvider provider)
    {
        try
        {
            var c = new Windows.Security.Credentials.PasswordVault().Retrieve(VaultResource, provider.ToString());
            var parts = c.Password.Split('|');
            return parts.Length > 0 && !string.IsNullOrEmpty(parts[0]) ? parts[0] : null;
        }
        catch { return null; }
    }

    // ---- 账号扩展：设备记录 / 经验值 / 排行榜 / 忘记密码 ----

    private string ApiRoot => (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');

    /// <summary>把服务器返回的（相对）头像文件名拼成完整可访问 URL。空则返回空串（用默认头像）。</summary>
    public string AvatarFullUrl(string? file)
    {
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(ApiRoot)) return "";
        return $"{ApiRoot}/uploads/avatars/{Uri.EscapeDataString(file!)}";
    }

    /// <summary>复制当前用户对象并替换头像地址（其余字段不变）。</summary>
    private AccountUser WithAvatar(AccountUser u, string url) => new()
    {
        Id = u.Id,
        DisplayName = u.DisplayName,
        Email = u.Email,
        AvatarUrl = url,
        Provider = u.Provider,
        Bio = u.Bio,
        Title = u.Title,
        TitleColor = u.TitleColor,
        Exp = u.Exp,
        // ★ 漏掉这两个字段会静默收回开发者权限：刷新头像会重建用户对象，
        //   下一次 Enforce 读到 CanDeveloper=false 就把开发者模式关了。
        IsAdmin = u.IsAdmin,
        CanDeveloper = u.CanDeveloper
    };

    private async Task<(bool Ok, string Json)> PostAccountAsync(object payload, CancellationToken ct = default)
    {
        // 封禁后所有账号在线操作一律停掉（申诉走 SubmitAppealAsync，单独放行）
        if (!OnlineGate.Allowed || string.IsNullOrWhiteSpace(ApiRoot)) return (false, "");
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"{ApiRoot}/api/account", content, ct).ConfigureAwait(true);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        OnlineGate.DetectBan(resp.StatusCode, json);
        return (resp.IsSuccessStatusCode, json);
    }

    /// <summary>
    /// 发后不管的 POST：异常一律吞掉（只记诊断）。
    ///
    /// `_ = Http.PostAsync(...)` 这种写法看着无害，其实很危险：没有人 await 的 Task
    /// 一旦抛异常（断网、DNS 失败、连接被中断），异常会一路留到 GC，由终结器线程重新抛出，
    /// 变成「未观察的 Task 异常」—— 日志里那份 HResult=0x80131500 就是它。
    /// </summary>
    private async Task FireAndForgetAsync(string url, string jsonPayload)
    {
        try
        {
            using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(url, content).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Account", "后台请求失败（忽略）: " + ex.Message);
        }
    }

    /// <summary>账号类 POST 的统一入口（走 /api/auth，用于登录 / 改密码等）。封禁时直接短路。</summary>
    private async Task<(bool Ok, string Json)> PostAuthAsync(object payload, CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed || string.IsNullOrWhiteSpace(ApiRoot)) return (false, "");
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"{ApiRoot}/api/auth", content, ct).ConfigureAwait(true);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        OnlineGate.DetectBan(resp.StatusCode, json);
        return (resp.IsSuccessStatusCode, json);
    }

    /// <summary>
    /// 改密码：用户记得原密码，或刚通过申诉拿到管理员给的临时密码（把临时密码当作 oldPassword 即可）都走这条。
    /// 后端校验 oldPassword，新密码至少 8 位；成功后所有会话失效，需要重新登录。
    /// </summary>
    public async Task<(bool Ok, string Message)> ChangePasswordAsync(string oldPassword, string newPassword)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录，无法修改密码");
            if (OnlineGate.Banned) return (false, "账号已被封禁，无法修改密码");

            var (ok, json) = await PostAuthAsync(new { action = "change_password", token, oldPassword, newPassword });
            if (!ok) return (false, ErrorMessage(json, "修改失败，请确认原密码是否正确"));
            return (true, ErrorMessage(json, "密码已更新，请用新密码重新登录"));
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "改密码失败: " + ex.Message); return (false, "网络错误：" + ex.Message); }
    }

    /// <summary>账号类 GET 的统一入口：封禁时直接短路；403 统一识别为封禁。</summary>
    private async Task<string?> GetAccountJsonAsync(string url, CancellationToken ct)
    {
        if (!OnlineGate.Allowed || string.IsNullOrWhiteSpace(ApiRoot)) return null;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        ClientInfo.Apply(client);
        using var resp = await client.GetAsync(url, ct).ConfigureAwait(true);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        if (OnlineGate.DetectBan(resp.StatusCode, json)) return null;
        return resp.IsSuccessStatusCode ? json : null;
    }

    /// <summary>供「已封禁」页点「重新检查状态」：重新走一次 /me，解封后自动恢复。</summary>
    public Task RevalidateAsync() => ValidateTokenAsync();

    /// <summary>
    /// 提交封禁申诉。这是封禁态下唯一保留的在线入口，服务端只写入 account_appeals 表，
    /// 不恢复任何其它权限。
    /// </summary>
    public async Task<(bool Ok, string Message)> SubmitAppealAsync(string reason, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ApiRoot))
                return (false, "服务器地址未配置，无法提交申诉");

            // ★ token 允许为空：旧版后台禁用账号时会删掉 user_sessions，客户端的
            //   /me 与申诉请求都会被判 401。这里仍把请求发出去，并带上本地用户 ID，
            //   服务端可凭「用户 ID + 该账号确实处于封禁态」受理申诉。
            //   绝不能在客户端先 return「登录状态已失效」把唯一出口堵死。
            var token = GetAccessToken(AccountProvider.Passport) ?? "";
            var userId = CurrentUser?.Id ?? LoadSnapshot()?.Id ?? "";
            var payload = JsonSerializer.Serialize(new
            {
                action = "appeal",
                token,
                username = userId,
                reason
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync($"{ApiRoot}/api/account", content, ct).ConfigureAwait(true);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);

            if (resp.IsSuccessStatusCode)
                return (true, ErrorMessage(json, "申诉已提交"));

            // 403 仍按统一闸门更新封禁原因；但申诉失败绝不清除登录态。
            OnlineGate.DetectBan(resp.StatusCode, json);

            // 401 的 message 是「登录状态已失效，请重新登录」，在封禁页上属于误导文案，
            // 不要原样透传（服务器会先用 username 兜底，走到这里说明确实无法验证）。
            if ((int)resp.StatusCode == 401)
                return (false, "会话已失效，请点\"重新检查状态\"后重试。");

            return (false, ErrorMessage(json, "提交失败"));
        }
        catch (Exception ex) { return (false, "提交失败：" + ex.Message); }
    }

    /// <summary>
    /// 记录「该账号连接过这台设备」。忘记密码靠它验证两台设备的序列号。
    /// 未登录 / 未配置服务器时静默忽略。
    /// </summary>
    public async Task RecordDeviceAsync(string? udid, string? serial, string? iosVersion, string? productType, string? ecid = null, string? capacity = null)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(udid)) return;
            // 只保存完整的正常模式设备资料：DFU / 恢复模式或读取失败时传上来的空机型 / 空系统 /
            // 空序列号会把服务器上已有的真实设备记录覆盖成“iOS 设备 / SN —”。这里再兜一层。
            if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(iosVersion) ||
                string.IsNullOrWhiteSpace(productType))
                return;

            var (ok, _) = await PostAccountAsync(new
            {
                action = "device",
                token,
                udid,
                serial = serial ?? "",
                iosVersion = iosVersion ?? "",
                productType = productType ?? "",
                ecid = ecid ?? "",
                capacity = capacity ?? ""
            }).ConfigureAwait(true);

            // 连接次数已 +1：广播一次，让正打开的账户页立即重新拉取资料，
            // 不用退出重进页面或重启 APP 才看到数字变化。
            if (ok) Changed?.Invoke();
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "记录设备失败（忽略）: " + ex.Message); }
    }

    /// <summary>上报一次经验事件（device_connect / flash / inspection_view / baseband_view）。</summary>
    public async Task<int> AddExpAsync(string eventName, string? reference = null)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return 0;

            var (ok, json) = await PostAccountAsync(new
            {
                action = "exp",
                token,
                @event = eventName,
                @ref = reference ?? ""
            }).ConfigureAwait(true);
            if (!ok) return 0;

            using var doc = JsonDocument.Parse(json);
            var granted = Int(doc.RootElement, "granted");
            var exp = Int(doc.RootElement, "exp");

            if (_user != null && exp > 0)
            {
                _user = new AccountUser
                {
                    Id = _user.Id,
                    DisplayName = _user.DisplayName,
                    Email = _user.Email,
                    AvatarUrl = _user.AvatarUrl,
                    Provider = _user.Provider,
                    Exp = exp,
                    Bio = _user.Bio,
                    Title = _user.Title,
                    TitleColor = _user.TitleColor,
                    // 重建对象必须带上权限位，否则「加一次经验」就把开发者模式收回
                    CanDeveloper = _user.CanDeveloper,
                    IsAdmin = _user.IsAdmin
                };
                SaveSnapshot(_user);
                Changed?.Invoke();
            }
            return granted;
        }
        catch { return 0; }
    }

    /// <summary>拉取当前账号档案（等级 / 排名 / 设备数 / 经验明细）。</summary>
    public async Task<AccountProfile?> GetProfileAsync(CancellationToken ct = default)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ApiRoot)) return null;

            var url = $"{ApiRoot}/api/account?action=profile&token={Uri.EscapeDataString(token)}";
            var json = await GetAccountJsonAsync(url, ct);
            if (json == null) return null;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("user", out var u)) return null;

            var profile = new AccountProfile
            {
                UserName = Str(u, "username"),
                DisplayName = Str(u, "displayName"),
                Exp = Int(u, "exp"),
                Level = Int(u, "level"),
                Devices = Int(root, "devices"),
                Connects = Int(root, "connects"),
                Rank = Int(root, "rank"),
                Bio = Str(u, "bio"),
                Title = Str(u, "title"),
                TitleColor = Str(u, "titleColor") is { Length: > 0 } tc2 ? tc2 : "gold",
                CreatedAt = Str(u, "createdAt"),
                JoinedDays = Int(root, "joinedDays"),
                DevicePublic = Bool(u, "devicePublic", true),
                IsSelf = true,
                IsAdmin = Bool(u, "isAdmin", false),
                CanDeveloper = Bool(u, "canDeveloper", false),
                AvatarUrl = AvatarFullUrl(Str(u, "avatar")),
                LastActive = Str(u, "lastActive"),
                LastActiveTs = Long(u, "lastActiveTs"),
                AllowFriendRequests = Bool(u, "allowFriendRequests", true)
            };

            if (root.TryGetProperty("breakdown", out var bd) && bd.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in bd.EnumerateObject())
                {
                    var times = p.Value.TryGetProperty("times", out var t) && t.TryGetInt32(out var ti) ? ti : 0;
                    var total = p.Value.TryGetProperty("total", out var s2) && s2.TryGetInt32(out var si) ? si : 0;
                    profile.Breakdown[p.Name] = (times, total);
                }
            }
            if (root.TryGetProperty("myDevices", out var devs) && devs.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in devs.EnumerateArray())
                {
                    profile.MyDevices.Add(new MyDevice
                    {
                        Udid = Str(d, "udid"),
                        Serial = Str(d, "serial"),
                        IosVersion = Str(d, "iosVersion"),
                        ProductType = Str(d, "productType"),
                        ConnectCount = Int(d, "connectCount"),
                        Ecid = Str(d, "ecid"),
                        Capacity = Str(d, "capacity"),
                        FirstSeen = Str(d, "firstSeen"),
                        LastSeen = Str(d, "lastSeen"),
                        Hidden = Bool(d, "isHidden", false)
                    });
                }
            }

            return profile;
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "拉取档案失败: " + ex.Message); return null; }
    }

    /// <summary>
    /// 查看别人的公开主页。服务器只返回卡片级设备信息（机型 / iOS / 连接次数），
    /// 拿不到序列号、ECID、UDID；对方关闭对外展示时 publicDevices 为空。
    /// </summary>
    public async Task<AccountProfile?> GetPublicProfileAsync(string userName, CancellationToken ct = default)
    {
        try
        {
            var name = (userName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(ApiRoot) || name.Length == 0) return null;

            var token = GetAccessToken(AccountProvider.Passport);
            var url = $"{ApiRoot}/api/account?action=user&name={Uri.EscapeDataString(name)}";
            if (!string.IsNullOrWhiteSpace(token)) url += "&token=" + Uri.EscapeDataString(token);
            var json = await GetAccountJsonAsync(url, ct);
            if (json == null) return null;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("user", out var u)) return null;

            var profile = new AccountProfile
            {
                UserName = Str(u, "username"),
                DisplayName = Str(u, "displayName"),
                Exp = Int(u, "exp"),
                Level = Int(u, "level"),
                Devices = Int(root, "devices"),
                Rank = Int(root, "rank"),
                Bio = Str(u, "bio"),
                Title = Str(u, "title"),
                TitleColor = Str(u, "titleColor") is { Length: > 0 } tc4 ? tc4 : "gold",
                CreatedAt = Str(u, "createdAt"),
                JoinedDays = Int(root, "joinedDays"),
                DevicePublic = Bool(root, "devicePublic", true),
                IsSelf = false,
                IsAdmin = Bool(u, "isAdmin", false),
                AvatarUrl = AvatarFullUrl(Str(u, "avatar")),
                LastActive = Str(u, "lastActive"),
                LastActiveTs = Long(u, "lastActiveTs"),
                FriendStatus = Str(root, "friendStatus"),
                AllowFriendRequests = Bool(root, "allowFriendRequests", true)
            };

            if (root.TryGetProperty("publicDevices", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in arr.EnumerateArray())
                {
                    profile.MyDevices.Add(new MyDevice
                    {
                        Udid = Str(d, "udid"),
                        Serial = Str(d, "serial"),
                        ProductType = Str(d, "productType"),
                        IosVersion = Str(d, "iosVersion"),
                        Ecid = Str(d, "ecid"),
                        Capacity = Str(d, "capacity"),
                        ConnectCount = Int(d, "connectCount"),
                        FirstSeen = Str(d, "firstSeen"),
                        LastSeen = Str(d, "lastSeen")
                    });
                }
            }

            return profile;
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "拉取他人主页失败: " + ex.Message); return null; }
    }

    /// <summary>搜索用户（用户 ID 或昵称模糊匹配，最多 20 条）。</summary>
    public async Task<List<UserSearchEntry>> SearchUsersAsync(string query, CancellationToken ct = default)
    {
        var list = new List<UserSearchEntry>();
        try
        {
            var q = (query ?? "").Trim();
            if (string.IsNullOrWhiteSpace(ApiRoot) || q.Length == 0) return list;

            var json = await GetAccountJsonAsync(
                $"{ApiRoot}/api/account?action=search&q={Uri.EscapeDataString(q)}", ct);
            if (json == null) return list;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var el in arr.EnumerateArray())
            {
                list.Add(new UserSearchEntry
                {
                    UserName = Str(el, "username"),
                    DisplayName = Str(el, "displayName"),
                    Exp = Int(el, "exp"),
                    Level = Int(el, "level"),
                    Bio = Str(el, "bio"),
                    Title = Str(el, "title"),
                    TitleColor = Str(el, "titleColor") is { Length: > 0 } tc5 ? tc5 : "gold"
                });
            }
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "搜索用户失败: " + ex.Message); }
        return list;
    }

    /// <summary>隐私：是否让别人在主页上看到我的设备卡片。</summary>
    public async Task<(bool Ok, string Message)> SetDevicePublicAsync(bool devicePublic)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录，无法修改");

            var (ok, json) = await PostAccountAsync(new { action = "set_privacy", token, devicePublic });
            if (!ok) return (false, ErrorMessage(json, "保存失败"));
            return (true, ErrorMessage(json, devicePublic ? "已开启对外展示" : "已关闭对外展示"));
        }
        catch (Exception ex) { return (false, "保存失败：" + ex.Message); }
    }

    /// <summary>经验排行榜。</summary>
    public async Task<List<LeaderboardEntry>> GetLeaderboardAsync(int limit = 50, CancellationToken ct = default)    {
        var list = new List<LeaderboardEntry>();
        try
        {
            if (string.IsNullOrWhiteSpace(ApiRoot)) return list;

            var json = await GetAccountJsonAsync($"{ApiRoot}/api/account?action=leaderboard&limit={limit}", ct);
            if (json == null) return list;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var el in arr.EnumerateArray())
            {
                list.Add(new LeaderboardEntry
                {
                    Rank = Int(el, "rank"),
                    UserName = Str(el, "username"),
                    DisplayName = Str(el, "displayName"),
                    Exp = Int(el, "exp"),
                    Level = Int(el, "level"),
                    Title = Str(el, "title"),
                    TitleColor = Str(el, "titleColor") is { Length: > 0 } tc3 ? tc3 : "gold"
                });
            }
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "拉取排行榜失败: " + ex.Message); }
        return list;
    }

    /// <summary>忘记密码第一步：拿到该账号两台设备的 iOS 版本（不含序列号）。</summary>
    public async Task<(bool Ok, string Message, List<ForgotDevice> Devices)> ForgotChallengeAsync(string userName)
    {
        var devices = new List<ForgotDevice>();
        try
        {
            var (ok, json) = await PostAccountAsync(new { action = "forgot_challenge", username = userName });
            if (!ok) return (false, ErrorMessage(json, "无法获取验证设备"), devices);

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("devices", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    devices.Add(new ForgotDevice
                    {
                        Index = Int(el, "idx"),
                        IosVersion = Str(el, "ios")
                    });
                }
            }
            return (devices.Count >= 2, devices.Count >= 2 ? "ok" : "该账号设备记录不足", devices);
        }
        catch (Exception ex) { return (false, "请求失败：" + ex.Message, devices); }
    }

    /// <summary>忘记密码第二步：校验两台设备序列号并设置新密码。</summary>
    public async Task<(bool Ok, string Message)> ForgotResetAsync(string userName,
        List<(int Index, string Serial)> answers, string newPassword)
    {
        try
        {
            var payload = new
            {
                action = "forgot_reset",
                username = userName,
                answers = answers.Select(a => new { idx = a.Index, serial = a.Serial }).ToArray(),
                newPassword
            };
            var (ok, json) = await PostAccountAsync(payload);
            return ok ? (true, "密码已重置，请用新密码登录") : (false, ErrorMessage(json, "重置失败"));
        }
        catch (Exception ex) { return (false, "请求失败：" + ex.Message); }
    }

    /// <summary>修改个人简介（自助）。</summary>
    public async Task<(bool Ok, string Message)> UpdateProfileAsync(string? bio)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");

            var text = NormalizeBio(bio);
            var (ok, json) = await PostAccountAsync(new { action = "update_profile", token, bio = text });
            if (!ok) return (false, ErrorMessage(json, "保存失败"));

            // 以服务端返回的 bio 为准：超长时后端会按字符截断，本地不保留被截掉的部分，
            // 否则「编辑框里的内容」和「下次打开时的内容」会不一致。
            var saved = text;
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("bio", out var b) && b.ValueKind == JsonValueKind.String)
                    saved = b.GetString() ?? text;
            }
            catch { }

            if (_user != null)
            {
                _user = new AccountUser
                {
                    Id = _user.Id,
                    DisplayName = _user.DisplayName,
                    Email = _user.Email,
                    AvatarUrl = _user.AvatarUrl,
                    Exp = _user.Exp,
                    Bio = saved,
                    Title = _user.Title,
                    TitleColor = _user.TitleColor,
                    Provider = _user.Provider,
                    // ★ 重建对象时必须带上权限位：漏拷会让「改一次简介」静默收回开发者模式
                    CanDeveloper = _user.CanDeveloper,
                    IsAdmin = _user.IsAdmin
                };
                SaveSnapshot(_user);
                Changed?.Invoke();
            }
            return (true, "简介已更新");
        }
        catch (Exception ex) { return (false, "保存失败：" + ex.Message); }
    }

    /// <summary>个人简介的最大字符数（与服务端 users.bio 的 VARCHAR(200) 对齐）。</summary>
    private const int MaxBioChars = 200;

    /// <summary>
    /// 多行文本入库前的规范化。
    /// WinUI 的 TextBox 用单独的 \r 表示换行，网页端习惯 \r\n —— 混着存会让再次编辑时
    /// 出现空行或丢行，所以统一成 \n。截断按字符算（不是 UTF-16 单元），
    /// 并且不切开 emoji 的代理对。
    /// </summary>
    private static string NormalizeBio(string? raw)
    {
        var s = (raw ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (s.Length <= MaxBioChars) return s;

        int cut = MaxBioChars;
        // 切点正好落在 emoji 的代理对中间（被丢弃的第一个字符是低代理项）时回退一位，
        // 否则截出来的字符串会在末尾留下半个字符。
        if (char.IsLowSurrogate(s[cut])) cut--;
        return s[..cut].TrimEnd();
    }

    /// <summary>
    /// 自助修改「用户名」(display_name)。用户 ID (username) 不在本接口可改范围内，
    /// 服务端 update_profile 也只认 displayName 字段，永远不会更新 username。
    /// </summary>
    public async Task<(bool Ok, string Message)> UpdateDisplayNameAsync(string displayName)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");

            var text = (displayName ?? "").Trim();
            if (text.Length == 0) return (false, "用户名不能为空");
            if (text.Length > 32) return (false, "用户名最多 32 个字符");

            var (ok, json) = await PostAccountAsync(
                new { action = "update_profile", token, displayName = text });
            if (!ok) return (false, ErrorMessage(json, "保存失败"));

            if (_user != null)
            {
                _user = new AccountUser
                {
                    Id = _user.Id,
                    DisplayName = text,
                    Email = _user.Email,
                    AvatarUrl = _user.AvatarUrl,
                    Exp = _user.Exp,
                    Bio = _user.Bio,
                    Title = _user.Title,
                    TitleColor = _user.TitleColor,
                    Provider = _user.Provider,
                    // 同上：漏拷会让「改个昵称」静默收回开发者模式
                    CanDeveloper = _user.CanDeveloper,
                    IsAdmin = _user.IsAdmin
                };
                SaveSnapshot(_user);
                Changed?.Invoke();      // 标题栏账户名 / 设置页卡片立即跟着刷新
            }
            return (true, "用户名已更新");
        }
        catch (Exception ex) { return (false, "保存失败：" + ex.Message); }
    }

    /// <summary>从「我的设备」里移除一台（只删记录，不影响设备本身）。</summary>
    // ---------------------------------------------------------------- 云验机

    /// <summary>云验机接口的统一 POST（/api/cloudcheck）；封禁时短路。</summary>
    private async Task<(bool Ok, string Json)> PostCloudCheckAsync(object payload, CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed || string.IsNullOrWhiteSpace(ApiRoot)) return (false, "");
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"{ApiRoot}/api/cloudcheck", content, ct).ConfigureAwait(true);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        OnlineGate.DetectBan(resp.StatusCode, json);
        return (resp.IsSuccessStatusCode, json);
    }

    /// <summary>我上传过的、尚未过期的云验机记录（最多 50 条，新的在前）。</summary>
    public async Task<List<CloudCheckRecord>> GetCloudChecksAsync(CancellationToken ct = default)
    {
        var list = new List<CloudCheckRecord>();
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return list;

            var (ok, json) = await PostCloudCheckAsync(new { action = "list", token }, ct);
            if (!ok || json.Length == 0) return list;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var it in arr.EnumerateArray())
            {
                list.Add(new CloudCheckRecord
                {
                    Code = it.TryGetProperty("code", out var c) ? (c.GetString() ?? "") : "",
                    Summary = it.TryGetProperty("summary", out var s) ? (s.GetString() ?? "") : "",
                    ProductType = it.TryGetProperty("productType", out var pt) ? (pt.GetString() ?? "") : "",
                    Model = it.TryGetProperty("model", out var md) ? (md.GetString() ?? "") : "",
                    ImageCount = it.TryGetProperty("imageCount", out var n) ? n.GetInt32() : 0,
                    CreatedAt = it.TryGetProperty("createdAt", out var cr) ? cr.GetInt64() : 0,
                    ExpiresAt = it.TryGetProperty("expiresAt", out var ex) ? ex.GetInt64() : 0,
                    RemainingSeconds = it.TryGetProperty("remainingSeconds", out var rm) ? rm.GetInt32() : 0,
                });
            }
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "拉取云验机记录失败: " + ex.Message); }
        return list;
    }

    /// <summary>改可见期：从现在起重新计算（1 小时 ~ 180 天）。</summary>
    public async Task<(bool Ok, string Message)> UpdateCloudCheckTtlAsync(string code, int ttlSeconds)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");

            var (ok, json) = await PostCloudCheckAsync(new
            {
                action = "update_ttl",
                token,
                code,
                ttlSeconds
            });
            return ok ? (true, "已更新可见期") : (false, ErrorMessage(json, "修改失败"));
        }
        catch (Exception) { return (false, "修改失败，请稍后重试。"); }
    }

    /// <summary>从服务器删除一条云验机记录（立即失效，查看码作废）。</summary>
    public async Task<(bool Ok, string Message)> DeleteCloudCheckAsync(string code)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");

            var (ok, json) = await PostCloudCheckAsync(new { action = "delete", token, code });
            return ok ? (true, "已删除") : (false, ErrorMessage(json, "删除失败"));
        }
        catch (Exception) { return (false, "删除失败，请稍后重试。"); }
    }

    public async Task<(bool Ok, string Message)> DeleteDeviceAsync(string udid)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");

            var (ok, json) = await PostAccountAsync(new { action = "delete_device", token, udid });
            return ok ? (true, "已移除") : (false, ErrorMessage(json, "移除失败"));
        }
        catch (Exception ex) { return (false, "移除失败：" + ex.Message); }
    }

    /// <summary>
    /// 单台设备是否对外展示。隐藏后别人（包括好友）在主页看不到这一台，
    /// 自己打开「我的账户」仍然能看到并随时恢复。
    /// </summary>
    public async Task<(bool Ok, string Message)> SetDeviceHiddenAsync(string udid, bool hidden)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");

            var (ok, json) = await PostAccountAsync(new { action = "device_hide", token, udid, hidden });
            return ok
                ? (true, hidden ? "已设为不对外展示" : "已恢复对外展示")
                : (false, ErrorMessage(json, "设置失败"));
        }
        catch (Exception ex) { return (false, "设置失败：" + ex.Message); }
    }

    /// <summary>设备记录不足时：留下联系方式，由管理员人工重置密码。</summary>
    public async Task<(bool Ok, string Message)> RequestResetAsync(string userName, string contact, string? message)
    {
        try
        {
            var (ok, json) = await PostAccountAsync(new
            {
                action = "reset_request",
                username = userName,
                contact,
                message = message ?? ""
            });
            if (!ok) return (false, ErrorMessage(json, "提交失败"));
            return (true, ErrorMessage(json, "申请已提交。"));
        }
        catch (Exception ex) { return (false, "提交失败：" + ex.Message); }
    }

    // ---- 头像 ----
    public async Task<(bool Ok, string Message, string AvatarUrl)> UploadAvatarAsync(byte[] data, string ext)
    {
        var token = GetAccessToken(AccountProvider.Passport);
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ApiRoot))
            return (false, "尚未登录或服务器未配置", "");
        if (data == null || data.Length == 0) return (false, "请选择一张图片", "");
        if (data.Length > 5 * 1024 * 1024) return (false, "头像大小不能超过 5MB", "");

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                action = "avatar_upload",
                token,
                data = Convert.ToBase64String(data),
                ext
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync($"{ApiRoot}/api/account", content).ConfigureAwait(true);
            var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(true);
            if (!resp.IsSuccessStatusCode) return (false, ErrorMessage(json, "上传失败"), "");

            var file = "";
            using (var doc = JsonDocument.Parse(json)) file = Str(doc.RootElement, "filename");
            var url = AvatarFullUrl(file);
            if (_user != null)
            {
                _user = WithAvatar(_user, url);
                SaveSnapshot(_user);
                Changed?.Invoke();
            }
            return (true, "头像已更新", url);
        }
        catch (Exception ex) { return (false, "上传失败：" + ex.Message, ""); }
    }

    public async Task<(bool Ok, string Message)> DeleteAvatarAsync()
    {
        var token = GetAccessToken(AccountProvider.Passport);
        if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");
        try
        {
            var (ok, json) = await PostAccountAsync(new { action = "avatar_delete", token });
            if (!ok) return (false, ErrorMessage(json, "删除失败"));
            if (_user != null)
            {
                _user = WithAvatar(_user, "");
                SaveSnapshot(_user);
                Changed?.Invoke();
            }
            return (true, "已恢复默认头像");
        }
        catch (Exception ex) { return (false, "删除失败：" + ex.Message); }
    }

    // ---- 好友 / 通知 / 隐私 / 心跳 ----

    /// <summary>向某用户发起好友申请。对方会收到通知，可选择接受 / 拒绝 / 屏蔽。</summary>
    public async Task<(bool Ok, string Message)> SendFriendRequestAsync(string userName, string? message = null)
    {
        var token = GetAccessToken(AccountProvider.Passport);
        if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");
        try
        {
            var (ok, json) = await PostAccountAsync(new { action = "friend_request", token, to = userName, message = message ?? "" });
            return ok ? (true, ErrorMessage(json, "好友申请已发送")) : (false, ErrorMessage(json, "发送失败"));
        }
        catch (Exception ex) { return (false, "发送失败：" + ex.Message); }
    }

    /// <summary>处理收到的好友申请：action = accept | reject | block。</summary>
    public async Task<(bool Ok, string Message)> RespondFriendRequestAsync(int requestId, string action)
    {
        var token = GetAccessToken(AccountProvider.Passport);
        if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");
        try
        {
            var (ok, json) = await PostAccountAsync(new { action = "friend_respond", token, requestId, act = action });
            return ok ? (true, ErrorMessage(json, "已处理")) : (false, ErrorMessage(json, "处理失败"));
        }
        catch (Exception ex) { return (false, "处理失败：" + ex.Message); }
    }

    /// <summary>我收到的待处理好友申请。</summary>
    public async Task<List<FriendRequestItem>> GetFriendRequestsAsync(CancellationToken ct = default)
    {
        var list = new List<FriendRequestItem>();
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ApiRoot)) return list;
            var json = await GetAccountJsonAsync(
                $"{ApiRoot}/api/account?action=friend_requests&token={Uri.EscapeDataString(token)}", ct);
            if (json == null) return list;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
            foreach (var el in arr.EnumerateArray())
                list.Add(new FriendRequestItem
                {
                    Id = Int(el, "id"),
                    UserName = Str(el, "username"),
                    DisplayName = Str(el, "displayName"),
                    AvatarUrl = Str(el, "avatar"),
                    Message = Str(el, "message"),
                    CreatedAt = Str(el, "createdAt")
                });
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "拉取好友申请失败: " + ex.Message); }
        return list;
    }

    /// <summary>我的好友列表（含对方在我视角下的最后活跃时间）。</summary>
    public async Task<List<FriendItem>> GetFriendsAsync(CancellationToken ct = default)
    {
        var list = new List<FriendItem>();
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ApiRoot)) return list;
            var json = await GetAccountJsonAsync(
                $"{ApiRoot}/api/account?action=friends&token={Uri.EscapeDataString(token)}", ct);
            if (json == null) return list;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
            foreach (var el in arr.EnumerateArray())
                list.Add(new FriendItem
                {
                    UserName = Str(el, "username"),
                    DisplayName = Str(el, "displayName"),
                    AvatarUrl = AvatarFullUrl(Str(el, "avatar")),
                    LastActive = Str(el, "lastActive"),
                    LastActiveTs = Long(el, "lastActiveTs"),
                    FriendSince = Str(el, "friendSince")
                });
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "拉取好友列表失败: " + ex.Message); }
        return list;
    }

    /// <summary>删除一个好友（双向解除）。</summary>
    public async Task<(bool Ok, string Message)> DeleteFriendAsync(string userName)
    {
        var token = GetAccessToken(AccountProvider.Passport);
        if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");
        try
        {
            var (ok, json) = await PostAccountAsync(new { action = "friend_delete", token, user = userName });
            return ok ? (true, ErrorMessage(json, "已删除该好友")) : (false, ErrorMessage(json, "删除失败"));
        }
        catch (Exception ex) { return (false, "删除失败：" + ex.Message); }
    }

    /// <summary>解除对某用户的屏蔽（屏蔽后对方才能再次向你发申请）。</summary>
    public async Task<(bool Ok, string Message)> UnblockUserAsync(string userName)
    {
        var token = GetAccessToken(AccountProvider.Passport);
        if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");
        try
        {
            var (ok, json) = await PostAccountAsync(new { action = "unblock", token, user = userName });
            return ok ? (true, ErrorMessage(json, "已解除屏蔽")) : (false, ErrorMessage(json, "操作失败"));
        }
        catch (Exception ex) { return (false, "操作失败：" + ex.Message); }
    }

    /// <summary>隐私：是否允许别人向我发送好友申请。</summary>
    public async Task<(bool Ok, string Message)> SetAllowFriendRequestsAsync(bool allow)
    {
        var token = GetAccessToken(AccountProvider.Passport);
        if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");
        try
        {
            var (ok, json) = await PostAccountAsync(new { action = "set_allow_friend", token, allow });
            return ok ? (true, ErrorMessage(json, allow ? "已允许好友申请" : "已关闭好友申请")) : (false, ErrorMessage(json, "保存失败"));
        }
        catch (Exception ex) { return (false, "保存失败：" + ex.Message); }
    }

    /// <summary>心跳：上报「我在线」。每分钟调用一次，好友据此看到我的最后活跃时间。</summary>
    public void PingActive()
    {
        // ★ 不能写成 `_ = PostAccountAsync(...)`：那样没有任何人 await 这个 Task，
        //   一旦断网 / 服务器中断连接（HttpIOException: The response ended prematurely），
        //   异常就成了「未观察的 Task 异常」，由终结器线程重新抛出 ——
        //   日志里那份 HResult=0x80131500 的崩溃报告就是它，用户还会看到一个错误框。
        //   走一个自带 try/catch 的 async 方法，失败只记诊断，绝不外泄。
        _ = PingActiveAsync();
    }

    private async Task PingActiveAsync()
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ApiRoot)) return;
            await PostAccountAsync(new { action = "ping", token }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // 心跳失败不影响任何功能，只留一行诊断
            DiagTracer.Trace("Account", "心跳上报失败（忽略）: " + ex.Message);
        }
    }

    /// <summary>好友的完整设备信息（仅互为好友可见，含 UDID / 序列号 / ECID）。</summary>
    public async Task<List<MyDevice>> GetFriendDevicesAsync(string userName, CancellationToken ct = default)
    {
        var list = new List<MyDevice>();
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ApiRoot)) return list;
            var json = await GetAccountJsonAsync(
                $"{ApiRoot}/api/account?action=friend_devices&name={Uri.EscapeDataString(userName)}&token={Uri.EscapeDataString(token)}", ct);
            if (json == null) return list;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("devices", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
            foreach (var d in arr.EnumerateArray())
                list.Add(new MyDevice
                {
                    Udid = Str(d, "udid"),
                    Serial = Str(d, "serial"),
                    IosVersion = Str(d, "iosVersion"),
                    ProductType = Str(d, "productType"),
                    Ecid = Str(d, "ecid"),
                    Capacity = Str(d, "capacity"),
                    ConnectCount = Int(d, "connectCount"),
                    FirstSeen = Str(d, "firstSeen"),
                    LastSeen = Str(d, "lastSeen")
                });
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "拉取好友设备失败: " + ex.Message); }
        return list;
    }

    /// <summary>我屏蔽过的用户（可在「设置」里逐个解除屏蔽）。</summary>
    public async Task<List<FriendItem>> GetBlockedAsync(CancellationToken ct = default)
    {
        var list = new List<FriendItem>();
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ApiRoot)) return list;
            var json = await GetAccountJsonAsync(
                $"{ApiRoot}/api/account?action=blocks&token={Uri.EscapeDataString(token)}", ct);
            if (json == null) return list;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
            foreach (var el in arr.EnumerateArray())
                list.Add(new FriendItem
                {
                    UserName = Str(el, "username"),
                    DisplayName = Str(el, "displayName"),
                    AvatarUrl = AvatarFullUrl(Str(el, "avatar"))
                });
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "拉取屏蔽列表失败: " + ex.Message); }
        return list;
    }

    /// <summary>我的通知列表（好友申请 / 申请结果等）。</summary>
    public async Task<List<AppNotification>> GetNotificationsAsync(CancellationToken ct = default)
    {
        var list = new List<AppNotification>();
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ApiRoot)) return list;
            var json = await GetAccountJsonAsync(
                $"{ApiRoot}/api/account?action=notifications&token={Uri.EscapeDataString(token)}", ct);
            if (json == null) return list;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
            foreach (var el in arr.EnumerateArray())
            {
                var note = new AppNotification
                {
                    Id = Int(el, "id"),
                    Type = Str(el, "type"),
                    Read = Bool(el, "read", false),
                    CreatedAt = Str(el, "createdAt")
                };
                if (el.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object)
                    // ★ JsonElement 仅在所属 JsonDocument 存活期间有效；doc 在方法结束即被 using 释放，
                    //   直接存 kv.Value 会留下悬空引用，之后读 .ValueKind 抛 ObjectDisposedException
                    //   （崩溃日志 FriendsPage.BuildNotifications）。.Clone() 得到独立副本，脱离文档生命周期。
                    foreach (var kv in p.EnumerateObject()) note.Payload[kv.Name] = kv.Value.Clone();
                list.Add(note);
            }
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "拉取通知失败: " + ex.Message); }
        return list;
    }

    private static int Int(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i
             : v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s) ? s : 0;
    }

    private static long Long(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var i) ? i
             : v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s) ? s : 0;
    }

    // ---- 私信（双向） ----
    // 普通用户可向任意管理员发私信（无需好友），用于提建议 / 报 Bug / 改 ID / 改密码等；
    // 管理员可以给任意用户发私信（同样是无需好友），用于回复用户提问或主动通知。
    // 收件箱、已读、删除、清空对双方都可用。

    /// <summary>管理员条目（普通用户据此选择私信对象；也用于展示在线状态）。</summary>
    public sealed class AdminEntry
    {
        public string UserName { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string AvatarUrl { get; init; } = "";

        /// <summary>最后活跃时间（服务器原样返回的字符串，可能为空）。</summary>
        public string LastActive { get; init; } = "";

        /// <summary>最近一分半内活跃过即视为「在线」。</summary>
        public bool IsOnline
        {
            get
            {
                if (string.IsNullOrWhiteSpace(LastActive)) return false;
                if (!DateTime.TryParse(LastActive, out var dt)) return false;
                return (DateTime.Now - dt).TotalMinutes < 1.5;
            }
        }

        public string PresenceText => IsOnline
            ? "在线"
            : string.IsNullOrWhiteSpace(LastActive) ? "未知活跃时间" : "上次上线 " + FriendHelpers.FriendlyAgo(LastActive);
    }

    /// <summary>收件箱里的一条私信。</summary>
    public sealed class MessageItem
    {
        public int Id { get; init; }
        public string FromUser { get; init; } = "";
        public string FromName { get; init; } = "";
        public string AvatarUrl { get; init; } = "";
        public string Content { get; init; } = "";
        public bool Read { get; init; }
        public string CreatedAt { get; init; } = "";

        /// <summary>发送者是不是管理员（管理员给自己的收件箱里恒为 false）。</summary>
        public bool FromAdmin { get; init; }
    }

    /// <summary>一段对话（和某个人之间的全部私信，按时间正序）。</summary>
    public sealed class MessageThread
    {
        public string UserName { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string AvatarUrl { get; init; } = "";
        public bool IsAdmin { get; init; }
        public string LastActive { get; init; } = "";
        public List<ThreadMessage> Items { get; init; } = new();
    }

    /// <summary>对话里的一条消息。</summary>
    public sealed class ThreadMessage
    {
        public int Id { get; init; }
        public bool Outgoing { get; init; }
        public string Content { get; init; } = "";
        public bool Read { get; init; }
        public string CreatedAt { get; init; } = "";
    }

    /// <summary>当前管理员列表（普通用户用于选择私信对象）。</summary>
    public async Task<List<AdminEntry>> GetAdminsAsync(CancellationToken ct = default)
    {
        var list = new List<AdminEntry>();
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ApiRoot)) return list;
            var json = await GetAccountJsonAsync(
                $"{ApiRoot}/api/account?action=admins&token={Uri.EscapeDataString(token)}", ct);
            if (json == null) return list;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
            foreach (var el in arr.EnumerateArray())
                list.Add(new AdminEntry
                {
                    UserName = Str(el, "username"),
                    DisplayName = Str(el, "displayName"),
                    AvatarUrl = AvatarFullUrl(Str(el, "avatar")),
                    LastActive = Str(el, "lastActive")
                });
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "拉取管理员列表失败: " + ex.Message); }
        return list;
    }

    /// <summary>拉取与某个用户的完整对话（同时会把对方发来的未读标记已读）。失败返回 null。</summary>
    public async Task<MessageThread?> GetThreadAsync(string userName, CancellationToken ct = default)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ApiRoot)) return null;
            if (string.IsNullOrWhiteSpace(userName)) return null;
            var url = $"{ApiRoot}/api/account?action=thread&with={Uri.EscapeDataString(userName)}&token={Uri.EscapeDataString(token)}";
            var json = await GetAccountJsonAsync(url, ct);
            if (json == null) return null;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("peer", out var p) || p.ValueKind != JsonValueKind.Object) return null;

            var thread = new MessageThread
            {
                UserName = Str(p, "username"),
                DisplayName = Str(p, "displayName"),
                AvatarUrl = AvatarFullUrl(Str(p, "avatar")),
                IsAdmin = Bool(p, "isAdmin", false),
                LastActive = Str(p, "lastActive")
            };
            if (root.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var el in arr.EnumerateArray())
                    thread.Items.Add(new ThreadMessage
                    {
                        Id = Int(el, "id"),
                        Outgoing = Bool(el, "outgoing", false),
                        Content = Str(el, "content"),
                        Read = Bool(el, "read", false),
                        CreatedAt = Str(el, "createdAt")
                    });
            return thread;
        }
        catch (Exception ex) { DiagTracer.Trace("Account", "拉取对话失败: " + ex.Message); return null; }
    }

    /// <summary>
    /// 发送私信：普通用户 → 管理员，或管理员 → 任意用户（两个方向都不需要好友关系）。
    /// </summary>
    public async Task<(bool Ok, string Message)> SendMessageAsync(string userName, string content)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录，无法发送");
            if (string.IsNullOrWhiteSpace(userName)) return (false, "请选择接收人");
            content = (content ?? "").Trim();
            if (content.Length == 0) return (false, "请输入内容");
            if (content.Length > 1000) content = content.Substring(0, 1000);
            var (ok, json) = await PostAccountAsync(new { action = "send_message", token, to = userName, content });
            if (!ok) return (false, ErrorMessage(json, "发送失败"));
            return (true, ErrorMessage(json, "已发送"));
        }
        catch (Exception ex) { return (false, "发送失败：" + ex.Message); }
    }

    /// <summary>普通用户向某管理员发送私信（无需好友关系）。</summary>
    public Task<(bool Ok, string Message)> SendMessageToAdminAsync(string userName, string content)
        => SendMessageAsync(userName, content);

    /// <summary>我的私信收件箱（所有人可用）。返回 (消息列表, 错误信息)；错误信息非空表示鉴权/网络问题。</summary>
    public async Task<(List<MessageItem> Items, string? Error)> GetInboxAsync(CancellationToken ct = default)
    {
        var list = new List<MessageItem>();
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ApiRoot))
                return (list, "尚未登录，无法查看收件箱");
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            ClientInfo.Apply(client);
            using var resp = await client.GetAsync(
                $"{ApiRoot}/api/account?action=messages&token={Uri.EscapeDataString(token)}", ct).ConfigureAwait(true);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
            if (!resp.IsSuccessStatusCode)
                // 把服务端 message 透出，避免被当成「收件箱为空」
                return (list, ErrorMessage(json, "无法读取收件箱"));
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return (list, "收件箱数据格式异常");
            foreach (var el in arr.EnumerateArray())
                list.Add(new MessageItem
                {
                    Id = Int(el, "id"),
                    FromUser = Str(el, "fromUser"),
                    FromName = Str(el, "fromName"),
                    AvatarUrl = AvatarFullUrl(Str(el, "avatar")),
                    FromAdmin = Bool(el, "fromAdmin", false),
                    Content = Str(el, "content"),
                    Read = Bool(el, "read", false),
                    CreatedAt = Str(el, "createdAt")
                });
            return (list, null);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Account", "拉取收件箱失败: " + ex.Message);
            return (list, "拉取收件箱失败：" + ex.Message);
        }
    }

    /// <summary>管理员标记私信已读；id&lt;=0 表示全部标记已读。</summary>
    public async Task<(bool Ok, string Message)> MarkMessageReadAsync(int id)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");
            var (ok, json) = await PostAccountAsync(new { action = "mark_message_read", token, id });
            if (!ok) return (false, ErrorMessage(json, "操作失败"));
            return (true, ErrorMessage(json, "已标记已读"));
        }
        catch (Exception ex) { return (false, "操作失败：" + ex.Message); }
    }

    /// <summary>管理员删除一条私信。</summary>
    public async Task<(bool Ok, string Message)> DeleteMessageAsync(int id)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || id <= 0) return (false, "参数错误");
            var (ok, json) = await PostAccountAsync(new { action = "delete_message", token, id });
            if (!ok) return (false, ErrorMessage(json, "删除失败"));
            return (true, ErrorMessage(json, "已删除"));
        }
        catch (Exception ex) { return (false, "删除失败：" + ex.Message); }
    }

    /// <summary>管理员清空自己的收件箱。</summary>
    public async Task<(bool Ok, string Message)> ClearMessagesAsync()
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");
            var (ok, json) = await PostAccountAsync(new { action = "clear_messages", token });
            if (!ok) return (false, ErrorMessage(json, "清空失败"));
            return (true, ErrorMessage(json, "已清空"));
        }
        catch (Exception ex) { return (false, "清空失败：" + ex.Message); }
    }

    /// <summary>删除一条通知。</summary>
    public async Task<(bool Ok, string Message)> DeleteNotificationAsync(int id)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token) || id <= 0) return (false, "参数错误");
            var (ok, json) = await PostAccountAsync(new { action = "delete_notification", token, id });
            if (!ok) return (false, ErrorMessage(json, "删除失败"));
            return (true, ErrorMessage(json, "已删除"));
        }
        catch (Exception ex) { return (false, "删除失败：" + ex.Message); }
    }

    /// <summary>标记通知已读；id&lt;=0 表示全部已读。</summary>
    public async Task<(bool Ok, string Message)> MarkNotificationReadAsync(int id)
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");
            var (ok, json) = await PostAccountAsync(new { action = "mark_notification_read", token, id });
            if (!ok) return (false, ErrorMessage(json, "操作失败"));
            return (true, ErrorMessage(json, "已标记已读"));
        }
        catch (Exception ex) { return (false, "操作失败：" + ex.Message); }
    }

    /// <summary>清空全部通知。</summary>
    public async Task<(bool Ok, string Message)> ClearNotificationsAsync()
    {
        try
        {
            var token = GetAccessToken(AccountProvider.Passport);
            if (string.IsNullOrWhiteSpace(token)) return (false, "尚未登录");
            var (ok, json) = await PostAccountAsync(new { action = "clear_notifications", token });
            if (!ok) return (false, ErrorMessage(json, "清空失败"));
            return (true, ErrorMessage(json, "已清空"));
        }
        catch (Exception ex) { return (false, "清空失败：" + ex.Message); }
    }

    private static bool Bool(JsonElement el, string name, bool fallback)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => v.TryGetInt32(out var i) && i != 0,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : fallback,
            _ => fallback
        };
    }

    // ---- 工具 ----

    /// <summary>把服务器返回的 {"error":"xxx","message":"人话"} 转成可读文案。</summary>
    /// <summary>
    /// 从服务端响应里取提示。
    ///
    /// 只放行业务文案（密码不正确、用户名已被占用）；服务端实现 / 配置 / 计费类原文
    /// 一律不进界面（<see cref="ErrText.Message"/> 守门）。错误码只写日志，
    /// 开发人员模式才附在文案后面。
    /// </summary>
    private static string ErrorMessage(string json, string fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);

            var msg = Str(doc.RootElement, "message");
            if (!string.IsNullOrWhiteSpace(msg)) return ErrText.Message(msg, fallback);

            var code = Str(doc.RootElement, "error");
            if (!string.IsNullOrWhiteSpace(code))
            {
                App.Log("服务端错误码: " + code);
                if (AppSettings.Instance.DeveloperMode) return fallback + "（" + code + "）";
            }
        }
        catch { }
        return fallback;
    }

    private static string Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) &&
           v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

    private static string CreateCodeVerifier()
    {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64Url(bytes);
    }

    private static string CreateCodeChallenge(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64Url(hash);
    }

    private static string Base64Url(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
