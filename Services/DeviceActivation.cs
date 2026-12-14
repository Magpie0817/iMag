using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using iMobileDevice;
using iMobileDevice.DiagnosticsRelay;
using iMobileDevice.Lockdown;
using iMobileDevice.Mobileactivation;
using iMobileDevice.Plist;

namespace iMag.Services;

/// <summary>激活过程中需要用户补的一项输入（Apple ID / 密码 / 验证码）。</summary>
public sealed class ActivationField
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string Placeholder { get; init; } = "";
    public bool Secure { get; init; }
}

/// <summary>激活服务器返回的表单（Buddyml）。字段由服务器给，不在客户端写死。</summary>
public sealed class ActivationForm
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public List<ActivationField> Fields { get; } = new();
    public Dictionary<string, string> ServerInfo { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public enum ActivationState
{
    Activated,
    /// <summary>设备有激活锁（或需要额外验证），要用户补 Apple ID / 密码后再提交一次。</summary>
    NeedCredentials,
    Failed,
}

public sealed class ActivationOutcome
{
    public ActivationState State { get; init; }
    public string Message { get; init; } = "";
    public ActivationForm? Form { get; init; }

    /// <summary>这一轮走的是不是 iOS 10+ 的会话流程（激活锁第二轮要沿用同一条路）。</summary>
    public bool SessionMode { get; init; }
}

/// <summary>
/// 设备激活（com.apple.mobileactivationd）。
///
/// 流程与 pymobiledevice3 / libideviceactivation 一致：
///   ① 向设备要一段会话信息（CreateTunnel1SessionInfoRequest）→ 发到 Apple 的 drmHandshake；
///   ② 拿握手结果让设备生成激活信息（CreateTunnel1ActivationInfoRequest）→ 发到 deviceActivation；
///   ③ 把返回的记录通过 HandleActivationInfoWithSessionRequest 交回设备。
/// iOS 10 起必须走这条带会话的路：直接 CreateActivationInfoRequest 的旧路服务器不再承认。
///
/// 激活锁：deviceActivation 会改回一份 Buddyml 表单，要求填 Apple ID 与密码。
/// 这里把表单原样交给界面，用户填完后按同样的表单格式再提交一次即可继续。
/// 服务器给什么字段就填什么字段，不在客户端假设字段名。
/// </summary>
public static class DeviceActivation
{
    private const string ActivationUrl = "https://albert.apple.com/deviceservices/deviceActivation";
    private const string HandshakeUrl = "https://albert.apple.com/deviceservices/drmHandshake";

    // Apple 激活服务按这个 UA 判断客户端类型，换成浏览器 UA 会被拒。
    private const string UserAgent = "iOS Device Activator (MobileActivation-20 built on Jan 15 2012 at 19:07:28)";

    // setup.app 判断「设置已完成」的键。写完要重启才生效。
    private static readonly string[] SetupDoneKeys =
    {
        "SetupDone", "SetupFinishedAllSteps", "AssistantPresented", "ForceNoBuddy",
        "WiFiPresented", "DictationPresented",
    };

    // 偏好写入按域名区分，大小写会被当成两个域；两种写法都写一遍，
    // 哪一个落到 Setup.app 读的那份都算成功。
    private static readonly string[] SetupDomains =
    {
        "com.apple.purplebuddy", "com.apple.PurpleBuddy",
    };

    // Setup.app 除了完成标记还会看 SetupVersion；缺这一项时标记齐全也可能重走流程。
    private const ulong SetupVersionValue = 11;

    /// <summary>激活状态是否为「未激活」。设备侧原始值是 Unactivated。</summary>
    public static bool IsUnactivated(string? state)
        => !string.IsNullOrWhiteSpace(state)
           && state.Trim().Equals("Unactivated", StringComparison.OrdinalIgnoreCase);

    /// <summary>iOS 10 及以后才走会话流程；版本读不到时按新系统处理。</summary>
    private static bool IsModernVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return true;
        var head = version.Trim().Split('.')[0];
        return !int.TryParse(head, out var major) || major >= 10;
    }

    /// <summary>
    /// 激活设备。answers 为上一次返回的表单（激活锁 / 二次验证时用），首次调用传 null。
    /// 同步阻塞，调用方放到后台线程。
    /// </summary>
    public static ActivationOutcome Activate(string udid, ActivatedAnswers? answers = null, string? productVersion = null)
    {
        if (string.IsNullOrWhiteSpace(udid))
            return Fail("没有可用的设备。");
        if (!NetworkState.Online)
            return Fail("需要Internet连接。");

        try
        {
            using var http = CreateHttpClient();

            // 激活锁的第二轮：只提交用户填的字段，不重新走握手
            if (answers != null)
            {
                var second = Post(http, ActivationUrl, new FormUrlEncodedContent(answers.ToPairs()));
                return Finish(udid, second, answers.SessionMode);
            }

            // iOS 9 及更早先走旧接口：那条路上的会话握手在老固件上不完整。
            // 版本未知或读不到时按新系统处理（新流程失败会自然报错）。
            var useSession = IsModernVersion(productVersion);

            // ① 设备侧：要一段会话信息；拿不到就退回旧的激活信息接口
            var blob = useSession ? CreateSessionInfo(udid, out _) : null;
            if (blob == null)
            {
                var legacyInfo = CreateActivationInfoLegacy(udid, out var legacyError);
                if (legacyInfo == null) return Fail(legacyError ?? "设备没有生成激活信息。");

                var legacyResponse = Post(http, ActivationUrl,
                    new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("activation-info", legacyInfo) }));
                return Finish(udid, legacyResponse, sessionMode: false);
            }

            // ② Apple 侧：drmHandshake（整份 plist 原样 POST）
            var handshakeContent = new StringContent(blob, Encoding.UTF8);
            handshakeContent.Headers.ContentType = new MediaTypeHeaderValue("application/x-apple-plist");
            var handshake = Post(http, HandshakeUrl, handshakeContent);
            if (handshake.Body.Length == 0)
                return Fail("激活服务器没有返回握手数据。");

            // ③ 设备侧：用握手结果生成激活信息
            var info = CreateActivationInfo(udid, Encoding.UTF8.GetString(handshake.Body), out var error);
            if (info == null) return Fail(error ?? "设备没有生成激活信息。");

            // ④ Apple 侧：提交激活信息
            var response = Post(http, ActivationUrl,
                new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("activation-info", info) }));
            return Finish(udid, response, sessionMode: true);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Activation", "激活异常: " + ex);
            return Fail("激活失败：" + ex.Message);
        }
    }

    /// <summary>提交结果 → 成功就写激活记录；回表单就说明要账号。</summary>
    private static ActivationOutcome Finish(string udid, HttpResult response, bool sessionMode)
    {
        var bodyText = Encoding.UTF8.GetString(response.Body);

        if (IsBuddyml(response.ContentType) || LooksLikeBuddyml(bodyText))
        {
            var form = ParseForm(bodyText);
            return new ActivationOutcome
            {
                State = ActivationState.NeedCredentials,
                Form = form,
                SessionMode = sessionMode,
                Message = string.IsNullOrWhiteSpace(form.Title) ? "需要 Apple ID 才能完成激活。" : form.Title!,
            };
        }

        if (response.Body.Length == 0)
            return Fail("激活服务器没有返回激活记录。");

        // 服务器明确报错时把原话带出来（例如 Device Unknown / 帐号密码错误），
        // 否则用户只会看到「设备没有接受激活记录」，不知道是哪一步不对。
        if (ExtractServerError(bodyText) is { } serverError)
            return Fail("激活失败：" + serverError);

        var ok = sessionMode
            ? ActivateWithSession(udid, response.Body, response.Headers, out var error)
            : ActivateRecord(udid, response.Body, out error);
        if (!ok) return Fail(error ?? "设备没有接受激活记录。");

        Acknowledge(udid);

        // 设备侧接受记录不等于真的激活：读一次激活状态确认。
        // 不确认就会出现「提示已激活、重启后还是 Setup.app」这种误报。
        var state = ReadActivationState(udid);
        for (int i = 0; i < 6 && IsUnactivated(state); i++)
        {
            System.Threading.Thread.Sleep(500);
            state = ReadActivationState(udid);
        }
        if (IsUnactivated(state))
        {
            DiagTracer.Trace("Activation", $"{udid}: 写入激活记录后状态仍是 {state}");
            return Fail("设备没有保留激活记录，请重试。");
        }

        DiagTracer.Trace("Activation", $"{udid}: 激活成功，状态={state ?? "未读到"}");
        return new ActivationOutcome { State = ActivationState.Activated, Message = L.T("DeviceActivation.Message.f483840a", "设备已激活。") };
    }

    /// <summary>
    /// 跳过设置（setup.app 直接进桌面）：写入 setup 完成的偏好，再重启设备。
    /// 必须在激活成功之后调用 —— 未激活时 lockdownd 会把 Setup.app 重新拉起来，写什么都没用。
    /// </summary>
    public static bool SkipSetup(string udid, out string message)
    {
        message = "";
        int written = 0;
        int best = 0;
        try
        {
            NativeGate.EnsureLoaded();
            lock (NativeGate.Gate)
            {
                var ld = LibiMobileDevice.Instance.Lockdown;
                var plist = LibiMobileDevice.Instance.Plist;
                using var device = DeviceEnumerator.Open(udid);
                if (ld.lockdownd_client_new_with_handshake(device, out LockdownClientHandle client, "iMag") != LockdownError.Success)
                {
                    message = "无法连接设备。";
                    return false;
                }

                using (client)
                {
                    // 设备自己还认为没激活时，先写设置再重启只会白跑一趟，直接说清楚
                    var state = ReadString(client, null, "ActivationState");
                    if (IsUnactivated(state))
                    {
                        message = "设备尚未激活，跳过设置不会生效。";
                        return false;
                    }

                    foreach (var domain in SetupDomains)
                    {
                        foreach (var key in SetupDoneKeys)
                        {
                            var value = plist.plist_new_bool((char)1);
                            if (value == null) continue;
                            var ret = ld.lockdownd_set_value(client, domain, key, value);
                            // lockdownd_set_value 会把 value 挂进请求字典并随之释放，所有权已经转走；
                            // 再让 SafeHandle 的终结器 free 一次就是堆损坏。
                            value.SetHandleAsInvalid();
                            if (ret == LockdownError.Success) written++;
                        }
                    }

                    // Setup.app 还看 SetupVersion，缺这一项时完成标记齐全也可能重走流程
                    if (ReadString(client, "com.apple.purplebuddy", "SetupVersion") == null)
                    {
                        var version = plist.plist_new_uint(SetupVersionValue);
                        if (version != null)
                        {
                            var ret = ld.lockdownd_set_value(client, "com.apple.purplebuddy", "SetupVersion", version);
                            version.SetHandleAsInvalid();
                            if (ret == LockdownError.Success) written++;
                        }
                    }

                    // 回读：写成功但没落盘的域，重启后设置照样重来
                    foreach (var domain in SetupDomains)
                    {
                        int ok = 0;
                        foreach (var key in SetupDoneKeys)
                            if (ReadBool(client, domain, key) == true) ok++;
                        if (ok > best) best = ok;
                        DiagTracer.Trace("Activation", $"{udid}: {domain} 回读 {ok}/{SetupDoneKeys.Length} 项");
                    }
                }
            }

            DiagTracer.Trace("Activation", $"{udid}: 写入 setup 完成标记 {written} 次，回读最多确认 {best}/{SetupDoneKeys.Length} 项");
            if (best == 0)
            {
                message = "设备没有接受设置状态。";
                return false;
            }

            // 偏好落盘需要一点时间，紧接着重启会把刚写的标记丢掉
            System.Threading.Thread.Sleep(1200);
            try { Restart(udid); message = "设置已跳过，设备正在重启。"; }
            catch { message = "设置已跳过，重启设备后生效。"; }
            return true;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Activation", "跳过设置异常: " + ex);
            message = "跳过设置失败，请稍后重试。";
            return false;
        }
    }

    /// <summary>读设备当前的激活状态（Activated / Unactivated）；读不到返回 null。</summary>
    public static string? ReadActivationState(string udid)
    {
        try
        {
            NativeGate.EnsureLoaded();
            lock (NativeGate.Gate)
            {
                var ld = LibiMobileDevice.Instance.Lockdown;
                using var device = DeviceEnumerator.Open(udid);
                if (ld.lockdownd_client_new_with_handshake(device, out LockdownClientHandle client, "iMag") != LockdownError.Success)
                    return null;
                using (client) return ReadString(client, null, "ActivationState");
            }
        }
        catch { return null; }
    }

    private static string? ReadString(LockdownClientHandle client, string? domain, string key)
    {
        try
        {
            var ld = LibiMobileDevice.Instance.Lockdown;
            var plist = LibiMobileDevice.Instance.Plist;
            if (ld.lockdownd_get_value(client, domain, key, out PlistHandle value) != LockdownError.Success || value == null)
                return null;
            using (value)
            {
                uint len = 0;
                plist.plist_to_xml(value, out string xml, ref len);
                return PlistXml.ParseString(xml);
            }
        }
        catch { return null; }
    }

    private static bool? ReadBool(LockdownClientHandle client, string? domain, string key)
    {
        var text = ReadString(client, domain, key);
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (text.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        return null;
    }

    // ------------------------------------------------------------------ 设备侧

    private static string? CreateSessionInfo(string udid, out string? error)
    {
        error = null;
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            var ma = LibiMobileDevice.Instance.Mobileactivation;
            using var device = DeviceEnumerator.Open(udid);
            if (!Ok(ma.mobileactivation_client_start_service(device, out MobileactivationClientHandle client, "iMag")))
            {
                error = "无法连接设备的激活服务。";
                return null;
            }

            using (client)
            {
                if (!Ok(ma.mobileactivation_create_activation_session_info(client, out PlistHandle blob)) || blob == null)
                {
                    error = "设备没有返回激活会话信息。";
                    return null;
                }
                using (blob) return ToXml(blob);
            }
        }
    }

    /// <summary>iOS 9 及更早：直接向设备要激活信息，不走 drmHandshake 会话。</summary>
    private static string? CreateActivationInfoLegacy(string udid, out string? error)
    {
        error = null;
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            var ma = LibiMobileDevice.Instance.Mobileactivation;
            using var device = DeviceEnumerator.Open(udid);
            if (!Ok(ma.mobileactivation_client_start_service(device, out MobileactivationClientHandle client, "iMag")))
            {
                error = "无法连接设备的激活服务。";
                return null;
            }

            using (client)
            {
                if (!Ok(ma.mobileactivation_create_activation_info(client, out PlistHandle info)) || info == null)
                {
                    error = "设备没有生成激活信息。";
                    return null;
                }
                using (info) return ToXml(info);
            }
        }
    }

    private static string? CreateActivationInfo(string udid, string handshakeXml, out string? error)
    {
        error = null;
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            var ma = LibiMobileDevice.Instance.Mobileactivation;
            var plist = LibiMobileDevice.Instance.Plist;

            using var handshake = PlistFromXml(plist, handshakeXml);
            if (handshake == null)
            {
                error = "激活服务器返回的数据无法解析。";
                return null;
            }

            using var device = DeviceEnumerator.Open(udid);
            if (!Ok(ma.mobileactivation_client_start_service(device, out MobileactivationClientHandle client, "iMag")))
            {
                error = "无法连接设备的激活服务。";
                return null;
            }

            using (client)
            {
                if (!Ok(ma.mobileactivation_create_activation_info_with_session(client, handshake, out PlistHandle info)) || info == null)
                {
                    error = "设备没有生成激活信息。";
                    return null;
                }
                using (info) return ToXml(info);
            }
        }
    }

    private static bool ActivateWithSession(string udid, byte[] record, Dictionary<string, string> headers, out string? error)
    {
        error = null;
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            var ma = LibiMobileDevice.Instance.Mobileactivation;
            var plist = LibiMobileDevice.Instance.Plist;

            // 激活记录按「原始响应字节」交给设备：先变成 base64 塞进 <data>，
            // 不经过字符串封送，任何非 ASCII 内容都不会在路上被转坏。
            var recordXml = "<plist version=\"1.0\"><data>" + Convert.ToBase64String(record) + "</data></plist>";
            using var recordHandle = PlistFromXml(plist, recordXml);
            if (recordHandle == null)
            {
                error = "激活记录无法解析。";
                return false;
            }

            using var headerHandle = PlistFromXml(plist, BuildDictXml(headers));
            using var device = DeviceEnumerator.Open(udid);
            if (!Ok(ma.mobileactivation_client_start_service(device, out MobileactivationClientHandle client, "iMag")))
            {
                error = "无法连接设备的激活服务。";
                return false;
            }

            using (client)
            {
                if (!Ok(ma.mobileactivation_activate_with_session(client, recordHandle, headerHandle)))
                {
                    error = "设备没有接受激活记录。";
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>旧流程：HandleActivationInfoRequest，激活记录同样按原始字节交给设备。</summary>
    private static bool ActivateRecord(string udid, byte[] record, out string? error)
    {
        error = null;
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            var ma = LibiMobileDevice.Instance.Mobileactivation;
            var plist = LibiMobileDevice.Instance.Plist;

            var recordXml = "<plist version=\"1.0\"><data>" + Convert.ToBase64String(record) + "</data></plist>";
            using var recordHandle = PlistFromXml(plist, recordXml);
            if (recordHandle == null)
            {
                error = "激活记录无法解析。";
                return false;
            }

            using var device = DeviceEnumerator.Open(udid);
            if (!Ok(ma.mobileactivation_client_start_service(device, out MobileactivationClientHandle client, "iMag")))
            {
                error = "无法连接设备的激活服务。";
                return false;
            }

            using (client)
            {
                if (!Ok(ma.mobileactivation_activate(client, recordHandle)))
                {
                    error = "设备没有接受激活记录。";
                    return false;
                }
            }
            return true;
        }
    }

    private static void Acknowledge(string udid)
    {
        try
        {
            NativeGate.EnsureLoaded();
            lock (NativeGate.Gate)
            {
                var ld = LibiMobileDevice.Instance.Lockdown;
                var plist = LibiMobileDevice.Instance.Plist;
                using var device = DeviceEnumerator.Open(udid);
                if (ld.lockdownd_client_new_with_handshake(device, out LockdownClientHandle client, "iMag") != LockdownError.Success)
                    return;

                using (client)
                {
                    var value = plist.plist_new_bool((char)1);
                    if (value == null) return;
                    ld.lockdownd_set_value(client, null, "ActivationStateAcknowledged", value);
                    value.SetHandleAsInvalid();   // 所有权已转给原生侧
                }
            }
        }
        catch (Exception ex)
        {
            // 没确认成功不算致命：设备的激活状态已经是 Activated
            DiagTracer.Trace("Activation", "写 ActivationStateAcknowledged 失败（忽略）: " + ex.Message);
        }
    }

    private static void Restart(string udid)
    {
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            var diag = LibiMobileDevice.Instance.DiagnosticsRelay;
            using var device = DeviceEnumerator.Open(udid);
            if (diag.diagnostics_relay_client_start_service(device, out DiagnosticsRelayClientHandle client, "iMag") != DiagnosticsRelayError.Success)
                throw new InvalidOperationException("无法连接设备。");

            using (client)
            {
                diag.diagnostics_relay_restart(client, DiagnosticsRelayAction.ActionFlagWaitForDisconnect);
            }
        }
    }

    // ------------------------------------------------------------------ Apple 侧

    private sealed record HttpResult(byte[] Body, string? ContentType, Dictionary<string, string> Headers);

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
    }

    private static HttpResult Post(HttpClient client, string url, HttpContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        using var response = client.SendAsync(request).GetAwaiter().GetResult();
        var body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in response.Headers)
            headers[h.Key] = string.Join(", ", h.Value);
        foreach (var h in response.Content.Headers)
            headers[h.Key] = string.Join(", ", h.Value);

        var type = response.Content.Headers.ContentType?.MediaType;
        DiagTracer.Trace("Activation", $"POST {url} → {(int)response.StatusCode} {type} {body.Length} 字节");
        return new HttpResult(body, type, headers);
    }

    /// <summary>从激活服务器的响应里取出错误说明；没有错误时返回 null。</summary>
    private static string? ExtractServerError(string body)
    {
        try
        {
            var dict = PlistXml.ParseDict(body);
            if (dict == null) return null;

            // 正常的激活记录里也可能带 Error 之类的键，先确认它不是一份记录
            foreach (var ok in new[] { "ActivationRecord", "iphone-activation", "device-activation", "activation-record" })
                if (dict.ContainsKey(ok)) return null;

            foreach (var key in new[] { "ErrorDescription", "Error", "errorDescription", "error" })
            {
                if (dict.TryGetValue(key, out var value) && value is string text && !string.IsNullOrWhiteSpace(text))
                    return text.Trim();
            }
        }
        catch { }
        return null;
    }

    private static bool IsBuddyml(string? contentType)
        => contentType != null && contentType.Contains("buddyml", StringComparison.OrdinalIgnoreCase);    private static bool LooksLikeBuddyml(string body)
        => body.Contains("<xmlui", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析激活服务器返回的 Buddyml 表单。
    ///
    /// 只取界面真正要用的东西：标题、说明、输入框（id / 文字 / 占位 / 是否密码）、
    /// serverInfo 里的隐藏参数（回传时原样带上）。元素名按 LocalName 匹配，
    /// 服务器换命名空间也不会整份表单丢掉。
    /// </summary>
    private static ActivationForm ParseForm(string xml)
    {
        var form = new ActivationForm();
        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root == null) return FallbackForm();

            var page = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "page");
            form.Title = page?.Descendants().FirstOrDefault(e => e.Name.LocalName == "navigationBar")?.Attribute("title")?.Value;
            form.Description = page?.Descendants().FirstOrDefault(e => e.Name.LocalName == "footer")?.Value?.Trim();

            foreach (var row in root.Descendants().Where(e => e.Name.LocalName == "editableTextRow"))
            {
                var id = row.Attribute("id")?.Value;
                if (string.IsNullOrWhiteSpace(id)) continue;
                form.Fields.Add(new ActivationField
                {
                    Id = id!,
                    Label = row.Attribute("label")?.Value ?? id!,
                    Placeholder = row.Attribute("placeholder")?.Value ?? "",
                    Secure = string.Equals(row.Attribute("secure")?.Value, "true", StringComparison.OrdinalIgnoreCase),
                });
            }

            var info = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "serverInfo");
            if (info != null)
                foreach (var a in info.Attributes())
                    form.ServerInfo[a.Name.LocalName] = a.Value;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Activation", "解析激活表单失败: " + ex.Message);
        }

        return form.Fields.Count == 0 ? FallbackForm() : form;
    }

    /// <summary>服务器回了 Buddyml 但一个输入框都没解析出来时的兜底：Apple ID + 密码。</summary>
    private static ActivationForm FallbackForm()
    {
        var form = new ActivationForm();
        form.Fields.Add(new ActivationField { Id = "appleId", Label = "Apple ID" });
        form.Fields.Add(new ActivationField { Id = "password", Label = L.T("AppStoreSignIn.PlaceholderText.002f6e53", "密码"), Secure = true });
        return form;
    }

    // ------------------------------------------------------------------ 小工具

    private static bool Ok(MobileactivationError err) => (int)err == 0;

    private static string? ToXml(PlistHandle handle)
    {
        uint len = 0;
        LibiMobileDevice.Instance.Plist.plist_to_xml(handle, out string xml, ref len);
        return string.IsNullOrEmpty(xml) ? null : xml;
    }

    private static PlistHandle? PlistFromXml(IPlistApi plist, string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        plist.plist_from_xml(xml, (uint)Encoding.UTF8.GetByteCount(xml), out PlistHandle handle);
        return handle;
    }

    private static string BuildDictXml(Dictionary<string, string> dict)
    {
        var sb = new StringBuilder("<plist version=\"1.0\"><dict>");
        foreach (var kv in dict)
        {
            if (string.IsNullOrEmpty(kv.Key)) continue;
            sb.Append("<key>").Append(Escape(kv.Key)).Append("</key>")
              .Append("<string>").Append(Escape(kv.Value ?? "")).Append("</string>");
        }
        sb.Append("</dict></plist>");
        return sb.ToString();
    }

    private static string Escape(string value) => System.Security.SecurityElement.Escape(value) ?? "";

    private static ActivationOutcome Fail(string message)
        => new() { State = ActivationState.Failed, Message = message };
}

/// <summary>用户填好的激活表单：字段值 + 服务器给的隐藏参数，一起回传。</summary>
public sealed class ActivatedAnswers
{
    public List<KeyValuePair<string, string>> Fields { get; } = new();
    public Dictionary<string, string> ServerInfo { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>与上一轮相同的激活通道（会话流程 / 旧流程）。</summary>
    public bool SessionMode { get; set; }

    public IEnumerable<KeyValuePair<string, string>> ToPairs()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in Fields)
        {
            if (seen.Add(kv.Key)) yield return kv;
        }
        foreach (var kv in ServerInfo)
        {
            if (seen.Add(kv.Key)) yield return kv;
        }
    }
}
