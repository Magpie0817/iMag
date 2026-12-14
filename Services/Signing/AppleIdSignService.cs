using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services.Signing;

/// <summary>Apple ID 登录 / 二次验证的进行状态。</summary>
public sealed class AppleIdLoginState
{
    public bool Ok { get; init; }
    public bool Need2Fa { get; init; }
    public string? Ticket { get; init; }
    public string Message { get; init; } = "";
}

/// <summary>服务端 Apple ID 签名能力的状态（进页面时探测一次）。</summary>
public sealed class AppleIdServiceStatus
{
    /// <summary>服务端已配置上游签名服务，可以真的申请。</summary>
    public bool Configured { get; init; }

    /// <summary>服务器上没有 /api/sign（服务端版本旧了，不是配置问题）。</summary>
    public bool EndpointMissing { get; init; }

    /// <summary>给用户看的结论。</summary>
    public string Message { get; init; } = "";
}

/// <summary>
/// Apple ID 免费开发者证书的申请入口。
///
/// ★ 为什么必须走服务端：
///   Apple 的登录接口要 anisette 设备数据（X-Apple-I-MD 等）和 SRP-6a 握手，
///   二次验证还要拿 trust token —— 这一整套放在客户端里，一旦某台机器的
///   设备指纹算错，Apple 会直接把账号判定为异常并**锁定**（连续错几次就锁）。
///   让服务器统一持有一套 anisette，客户端只过 HTTPS 拿结果，账号安全得多。
///
/// 所以这里实现的是客户端侧协议：服务端按下面的约定返回 JSON 即可。
///   POST {api}/api/sign  { action:"start",  apple_id, password }
///        → { ok:true, need_2fa:true|false, ticket:"..." }
///   POST {api}/api/sign  { action:"verify", ticket, code }
///        → { ok:true, ticket:"..." }
///   POST {api}/api/sign  { action:"cert", ticket, udid, device_name, bundle_id, app_name }
///        → { ok:true, p12:"base64", p12_password:"...", mobileprovision:"base64",
///            team_id:"ABCDE12345", expires_at:"2026-11-16" }
///   失败一律 → { ok:false, error:"invalid_credentials", message:"可选的中文原因" }
///
/// 服务端没开通（404 / 501 / not_available）时，界面会明确提示改用 .p12 证书签名，
/// 而不是让用户对着「未知错误」猜。
/// </summary>
public static class AppleIdSignService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90) };

    /// <summary>服务端是否配置过地址（没有地址就完全不可能申请）。</summary>
    public static bool Available => !string.IsNullOrWhiteSpace(AppSettings.Instance.ApiBaseUrl);

    /// <summary>
    /// Apple ID 自签当前不可用：2026-10-12 起 Apple 停止为模拟设备颁发免费证书。
    /// 界面据此直接给出结论并把表单收起，不再让用户填完账号密码再等一次失败。
    /// 找到可用的替代链路后把这里改成 false，界面会自动恢复。
    /// </summary>
    public static bool Unavailable => true;

    /// <summary>不可用时给用户看的原因。</summary>
    public const string UnavailableReason =
        "2026年10月12日起，Apple 停止为模拟设备颁发证书。我们正在寻求解决办法，在此之前无法使用 Apple ID 自签。";

    /// <summary>
    /// 问一下服务器：Apple ID 签名到底开没开。
    ///
    /// 之所以要单独探一次：以前只能等用户点了「登录并申请证书」→ 服务器 404 →
    /// 一律显示「服务器未开通」，用户分不清是「服务端版本旧了」「没配上游服务」
    /// 还是「自己网络问题」。现在进页面就把结论写在 Apple ID 面板上方。
    /// </summary>
    public static async Task<AppleIdServiceStatus> ProbeAsync(CancellationToken ct)
    {
        if (!Available)
            return new AppleIdServiceStatus { Message = L.T("AppleIdSignService.Message.1b6121eb", "还没有配置服务器地址") };

        try
        {
            var (_, json) = await PostAsync(new { action = "status" }, ct).ConfigureAwait(true);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var e))
            {
                var code = e.GetString() ?? "";
                if (code == "endpoint_missing")
                    return new AppleIdServiceStatus
                    {
                        EndpointMissing = true,
                        Message = "当前服务器不支持 Apple ID 签名，请改用证书签名。"
                    };
                return new AppleIdServiceStatus { Message = MapError(code, null) };
            }

            bool configured = root.TryGetProperty("configured", out var c) && c.ValueKind == JsonValueKind.True;
            return new AppleIdServiceStatus
            {
                Configured = configured,
                Message = configured
                    ? "签名服务可用"
                    : "签名服务不可用，请改用证书签名。"
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            App.Log("探测 Apple ID 签名服务失败: " + ex.Message);
            return new AppleIdServiceStatus { Message = "无法探测签名服务：" + ex.Message };
        }
    }

    public static async Task<AppleIdLoginState> StartAsync(string appleId, string password, CancellationToken ct)
    {
        // ★ 密码只能走 HTTPS。
        //   现在的 ApiBaseUrl 常见形态是 http://1.2.3.4，这条请求会把 Apple ID 密码明文发出去 ——
        //   宁可这条功能不可用，也不能让用户在不知情的情况下裸奔。本机回环调试放行。
        if (!IsSecureEndpoint())
        {
            App.Log("Apple ID 登录被拦下：服务器地址不是 HTTPS");
            return new AppleIdLoginState { Ok = false, Message = MapError("insecure_transport", null) };
        }

        var (_, json) = await PostAsync(new { action = "start", apple_id = appleId, password }, ct).ConfigureAwait(true);
        return Parse(json);
    }

    /// <summary>
    /// 服务器地址是否为 HTTPS（或本机回环）。
    /// 开发者可以在「开发人员选项」里显式打开 <see cref="AppSettings.AllowInsecureSign"/> 放行 http，
    /// 那是自担风险的调试开关，普通用户永远走不到这里。
    /// </summary>
    public static bool IsSecureEndpoint()
    {
        var api = AppSettings.Instance.ApiBaseUrl?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(api)) return true;          // 没配地址由后面统一报错
        if (!Uri.TryCreate(api, UriKind.Absolute, out var uri)) return true;

        if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) || uri.IsLoopback) return true;

        return AppSettings.Instance.AllowInsecureSign;
    }

    /// <summary>地址是 http 且没开调试开关 —— 供界面提前提示，别等用户点了按钮才报错。</summary>
    public static bool NeedsHttps =>
        !string.IsNullOrWhiteSpace(AppSettings.Instance.ApiBaseUrl) && !IsSecureEndpoint();

    public static async Task<AppleIdLoginState> VerifyAsync(string ticket, string code, CancellationToken ct)
    {
        var (_, json) = await PostAsync(new { action = "verify", ticket, code }, ct).ConfigureAwait(true);
        return Parse(json);
    }

    /// <summary>
    /// 申请证书并把 p12 / 描述文件入库。成功时返回可直接用于签名的 <see cref="SigningCert"/>。
    /// </summary>
    public static async Task<(bool Ok, string Message, SigningCert? Cert)> IssueAsync(
        string ticket, string udid, string deviceName, string bundleId, string appName, CancellationToken ct)
    {
        var (ok, json) = await PostAsync(new
        {
            action = "cert",
            ticket,
            udid,
            device_name = deviceName,
            bundle_id = bundleId,
            app_name = appName
        }, ct).ConfigureAwait(true);

        if (!ok)
        {
            var state = Parse(json);
            return (false, state.Message, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var p12 = Convert.FromBase64String(root.GetProperty("p12").GetString() ?? "");
            var provision = Convert.FromBase64String(root.GetProperty("mobileprovision").GetString() ?? "");
            var p12Password = root.TryGetProperty("p12_password", out var pw) ? pw.GetString() ?? "" : "";

            var tmp = Path.Combine(Path.GetTempPath(), "iMagSign", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            var p12Path = Path.Combine(tmp, "appleid.p12");
            var provPath = Path.Combine(tmp, "appleid.mobileprovision");
            await File.WriteAllBytesAsync(p12Path, p12, ct).ConfigureAwait(true);
            await File.WriteAllBytesAsync(provPath, provision, ct).ConfigureAwait(true);

            var cert = SigningCertStore.Add(p12Path, provPath, p12Password, CertKind.AppleId, null, null);
            cert.Kind = CertKind.AppleId;
            cert.Subject = "Apple ID：" + (root.TryGetProperty("apple_id", out var aid) ? aid.GetString() : "免费证书");

            try { Directory.Delete(tmp, true); } catch { }

            return (true, "证书申请成功（有效期 " +
                (cert.CertNotAfter is { } d ? d.ToLocalTime().ToString("yyyy-MM-dd") : "7 天") + "）", cert);
        }
        catch (Exception ex)
        {
            App.Log("Apple ID 证书入库失败: " + ex);
            return (false, "证书已申请但保存失败：" + ex.Message, null);
        }
    }

    // ---- 内部 ----

    private static async Task<(bool Ok, string Json)> PostAsync(object payload, CancellationToken ct)
    {
        var api = AppSettings.Instance.ApiBaseUrl?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(api))
            return (false, JsonSerializer.Serialize(new
            {
                error = "not_available",
                message = "还没有配置服务器地址，无法申请 Apple ID 证书"
            }));

        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(api + "/api/sign", content, ct).ConfigureAwait(true);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);

            // 404 / 501 要分开说：404 是「服务器上根本没有这个接口」（版本没更新），
            // 501 才是「接口在，但不支持」。以前两种情况都报「未开通」，用户没法判断该改什么。
            if ((int)resp.StatusCode == 404)
                return (false, "{\"error\":\"endpoint_missing\"}");
            if ((int)resp.StatusCode == 501)
                return (false, "{\"error\":\"not_available\"}");

            return (resp.IsSuccessStatusCode, json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            App.Log("申请 Apple ID 证书失败: " + ex.Message);
            return (false, JsonSerializer.Serialize(new
            {
                error = "network",
                message = "连接服务器失败：" + ex.Message
            }));
        }
    }

    private static AppleIdLoginState Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            bool ok = root.TryGetProperty("ok", out var okv) && okv.ValueKind == JsonValueKind.True;
            if (!ok)
            {
                var code = root.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "unknown";
                var serverMessage = root.TryGetProperty("message", out var m) ? m.GetString() : null;
                return new AppleIdLoginState { Ok = false, Message = MapError(code, serverMessage) };
            }

            return new AppleIdLoginState
            {
                Ok = true,
                Need2Fa = root.TryGetProperty("need_2fa", out var tf) && tf.ValueKind == JsonValueKind.True,
                Ticket = root.TryGetProperty("ticket", out var t) ? t.GetString() : null
            };
        }
        catch (Exception ex)
        {
            App.Log("解析 Apple ID 申请结果失败: " + ex.Message + " / " + json);
            return new AppleIdLoginState { Ok = false, Message = L.T("AppleIdSignService.Message.fcdc1041", "服务端返回了无法识别的内容，请稍后重试") };
        }
    }

    /// <summary>把错误码翻成用户能看懂、并且知道下一步怎么办的中文。不暴露服务端实现细节。</summary>
    private static string MapError(string code, string? serverMessage)
    {
        if (!string.IsNullOrWhiteSpace(serverMessage) && code is "unknown" or "server_error")
            return serverMessage!;

        return code switch
        {
            "invalid_credentials" => "Apple ID 或密码错误",
            "account_locked" => "Apple ID 已被锁定，请先解锁后重试",
            "two_factor_required" => "该 Apple ID 需要验证码",
            "invalid_code" => "验证码错误或已过期",
            "device_limit" => "该 Apple ID 的设备数量已达上限，请换一个 Apple ID",
            "cert_limit" => "该 Apple ID 的证书数量已达上限，请先撤销一个后重试",
            "app_limit" => "该 Apple ID 的 App ID 已达上限，请先删除不用的",
            "not_developer" => "该 Apple ID 尚未同意开发者协议",
            "rate_limited" => "请求过于频繁，请稍后重试",
            "not_available" => "当前服务器不支持 Apple ID 签名，请改用证书签名",
            "endpoint_missing" => "当前服务器不支持 Apple ID 签名，请改用证书签名",
            "not_configured" => "签名服务不可用，请改用证书签名",
            "upstream_unreachable" => "签名服务连接失败，请稍后重试",
            "upstream_bad_response" => "签名服务返回异常，请稍后重试",
            "insecure_transport" => "服务器使用 HTTP 明文传输，密码未发送。请改用 HTTPS，或在开发人员选项中允许 HTTP",
            "method_not_allowed" or "bad_request" => "请求被拒绝，请检查服务器地址",
            "network" => serverMessage ?? "网络连接失败，请检查网络后重试",
            "session_expired" => "登录已过期，请重新输入 Apple ID 和密码",
            _ => string.IsNullOrWhiteSpace(serverMessage) ? "申请失败（" + code + "）" : serverMessage!
        };
    }
}
