using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace iMag.Services.Store;

/// <summary>
/// 把 Apple 的根证书补进 Windows 的「受信任的根证书颁发机构」。
///
/// 为什么需要：Apple 的登录链路要连 <c>gsa.apple.com</c>，它的证书链是
/// <c>gsa.apple.com ← Apple Server Authentication CA ← Apple Root CA</c>。
/// 部分 Windows 安装（精简版镜像、关过根证书自动更新的机器）里**一棵 Apple 根证书都没有**，
/// 于是 SChannel 与 Go 都判定「证书链不受信任」。ipatool 在这种情况下会去
/// <c>www.apple.com</c> 下载 AppleIncRootCertificate.cer 补进自己进程的证书池，
/// 而国内网络访问该地址会被 Apple 的 Shield 页面挡成 403 —— 表现出来就是
/// <c>download Apple root: HTTP 403</c>，登录直接死在第一步。
///
/// 解决办法不是绕开 403，而是**让它根本不需要下载**：登录前把 Apple Root CA 装进
/// 当前用户的根证书库，TLS 握手一次成功，ipatool 就不会走那条兜底分支。
/// 顺带我们自己的 HTTPS 请求（anisette 等）也一起恢复正常。
///
/// 证书是随包分发的 Apple 公开根证书（Apple 自己就在官网上公开提供），
/// 安装前会校验 SHA-256，不是从网络临时抓的东西。
/// </summary>
public static class AppleRootTrust
{
    /// <summary>Apple Root CA（2006，序列号 02，有效期到 2035）DER 的 SHA-256。</summary>
    private const string AppleRootSha256 = "B0B1730ECBC7FF4505142C49F1295E6EDA6BCAED7E2C68C5BE91B5A11001F024";

    /// <summary>同一张证书的 SHA-1 指纹，用来判断库里是否已经有它。</summary>
    private const string AppleRootThumbprint = "611E5B662C593A08FF58D14AE22452D198DF6C60";

    /// <summary>Apple 登录用的服务器（只用来验证 TLS 是否已经能过）。</summary>
    private const string ProbeHost = "gsa.apple.com";

    private static bool _attempted;
    private static bool _ok;
    private static string _status = "未检查";

    /// <summary>最近一次检查/安装的结果，只进日志与开发者诊断。</summary>
    public static string Status => _status;

    /// <summary>是否已经能信任 Apple 的证书链（本进程内缓存结果）。</summary>
    public static bool IsTrusted
    {
        get
        {
            if (!_attempted) Ensure();
            return _ok;
        }
    }

    /// <summary>
    /// 确保 Apple Root CA 在受信任根证书库里。幂等，只做一次；失败不抛异常
    /// （登录仍会尝试，失败时由 ipatool 的日志给出结论）。
    /// </summary>
    public static bool Ensure()
    {
        if (_attempted) return _ok;
        _attempted = true;

        try
        {
            if (Installed())
            {
                _ok = true;
                _status = "已信任（系统证书库中已有 Apple Root CA）";
                DiagTracer.Trace("AppStore", "Apple 根证书：" + _status);
                return true;
            }

            var path = LocateCertFile();
            if (path == null)
            {
                _status = "缺少随包证书 Tools/ipatool/AppleRootCA.cer";
                App.Log("Apple 根证书：" + _status);
                return false;
            }

            byte[] der = File.ReadAllBytes(path);
            string hash = Convert.ToHexString(SHA256.HashData(der));
            if (!string.Equals(hash, AppleRootSha256, StringComparison.OrdinalIgnoreCase))
            {
                _status = "随包证书校验失败（SHA-256 不符），已忽略";
                App.Log("Apple 根证书：" + _status);
                return false;
            }

            // ① 走证书库 API：当前用户根库，不需要管理员，也不会弹 UAC
            string apiError = TryAddByApi(der);
            if (apiError.Length == 0 && Installed())
            {
                _ok = true;
                _status = "已安装到当前用户根证书库";
                App.Log("Apple 根证书：" + _status);
                return true;
            }

            // ② 退一步用 certutil（有些精简系统上 API 写入被策略拦掉）
            string cmdError = TryAddByCertutil(path);
            if (Installed())
            {
                _ok = true;
                _status = "已通过 certutil 安装到当前用户根证书库";
                App.Log("Apple 根证书：" + _status);
                return true;
            }

            _status = $"安装失败（API: {Describe(apiError)}；certutil: {Describe(cmdError)}）";
            App.Log("Apple 根证书：" + _status);
            // 自动安装被系统策略挡住时，用户手动跑一次这条命令即可（日志里给出完整路径）
            App.Log($"Apple 根证书：可手动执行 certutil -addstore -user Root \"{path}\"");
            return false;
        }
        catch (Exception ex)
        {
            _status = "安装异常: " + ex.Message;
            App.Log("Apple 根证书：" + _status);
            return false;
        }
    }

    /// <summary>
    /// 用一次真实握手确认「Apple 的证书链现在能不能过」。
    /// 只看结果不关心内容：这是给日志用的判据，不参与任何业务判断。
    /// </summary>
    public static bool ProbeTls()
    {
        try
        {
            using var tcp = new TcpClient();
            if (!tcp.ConnectAsync(ProbeHost, 443).Wait(TimeSpan.FromSeconds(8))) return false;

            using var ssl = new SslStream(tcp.GetStream(), false);
            ssl.AuthenticateAsClient(ProbeHost);
            DiagTracer.Trace("AppStore", $"TLS 自检：{ProbeHost} 通过");
            return true;
        }
        catch (Exception ex)
        {
            // 只进开发者诊断：这里是技术细节，界面上不显示
            DiagTracer.Trace("AppStore", $"TLS 自检：{ProbeHost} 失败（{ex.GetType().Name}）");
            return false;
        }
    }

    // ---------------------------------------------------------------- 内部

    private static bool Installed()
    {
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            try
            {
                using var store = new X509Store(StoreName.Root, location);
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                foreach (var cert in store.Certificates)
                {
                    string thumb = cert.Thumbprint ?? "";
                    if (string.Equals(thumb, AppleRootThumbprint, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("AppStore", $"枚举 {location} 根证书失败: {ex.Message}");
            }
        }
        return false;
    }

    private static string TryAddByApi(byte[] der)
    {
        try
        {
            var cert = new X509Certificate2(der);
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(cert);
            store.Close();
            return "";
        }
        catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
    }

    private static string TryAddByCertutil(string path)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "certutil.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-addstore");
            psi.ArgumentList.Add("-user");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("Root");
            psi.ArgumentList.Add(path);

            using var proc = Process.Start(psi);
            if (proc == null) return "certutil 启动失败";
            if (!proc.WaitForExit(20_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return "certutil 超时";
            }
            return proc.ExitCode == 0 ? "" : "certutil 退出码 " + proc.ExitCode;
        }
        catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
    }

    private static string Describe(string error) => error.Length == 0 ? "无返回" : error;

    /// <summary>在应用目录（含开发期向上若干层）里找随包证书。</summary>
    private static string? LocateCertFile()
    {
        var dirs = new System.Collections.Generic.List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "Tools", "ipatool"),
        };

        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
                dirs.Add(Path.Combine(dir.FullName, "Tools", "ipatool"));
        }
        catch { }

        foreach (var d in dirs)
        {
            try
            {
                var p = Path.Combine(d, "AppleRootCA.cer");
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }
}
