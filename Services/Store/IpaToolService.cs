using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services.Store;

/// <summary>
/// 用 ipatool 从 App Store 取包（含任意历史版本）。
///
/// 为什么走外部工具而不是自己实现：Apple 从 2026-08 起要求登录请求带
/// <c>X-Apple-ActionSignature</c>（由私有 CommerceKit / CoreFP 计算的 SAP 签名），
/// 缺它就只在 403 / 204 / 404 之间轮换、响应体为空。ipatool 的做法是用 Unicorn
/// 在用户态模拟执行 macOS 上的那套私有组件来算签名 —— 这件事我们不可能在 C# 里重做，
/// 所以直接复用它的二进制（MIT 许可），我们只负责驱动与展示。
///
/// 命令都是 <c>--non-interactive</c>，绝不等待 stdin：界面一旦卡在子进程的标准输入上，
/// 用户看到的就是「点了没反应」。
/// </summary>
public sealed class IpaToolService
{
    public static IpaToolService Shared { get; } = new();

    /// <summary>ipatool 的登录态与运行时缓存在这里（首次登录会下载约 100 MB 的组件）。</summary>
    public static string HomeDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag", "ipatool");

    /// <summary>下载的 IPA 落盘位置。</summary>
    public static string DownloadDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "iMag");

    private static string PassphrasePath => Path.Combine(HomeDir, "keychain.pass");

    public string? ExecutablePath { get; private set; }

    public bool IsAvailable => ExecutablePath is { Length: > 0 };

    private IpaToolService()
    {
        ExecutablePath = Locate();
        SeedUnicornRuntime();
    }

    // ---------------------------------------------------------------- Unicorn 运行时

    /// <summary>ipatool 用的 Unicorn 版本（写死是它的常量，不跟着我们变）。</summary>
    private const string UnicornVersion = "2.1.4";

    /// <summary>
    /// 缓存目录名就是 <c>libunicorn.dll</c> 自己的 SHA256，所以只要把同名同哈希的 DLL
    /// 放到 <c>%LOCALAPPDATA%\ipatool\unicorn\2.1.4\&lt;哈希&gt;\</c>，ipatool 就会认为
    /// 运行时已就绪、**完全跳过那次 17 MB 的 GitHub 下载**。
    ///
    /// 这一段是本项目对 ipatool 唯一"魔改"的地方，但只是把它自己的缓存格式填好，不改二进制。
    /// 不做的话，国内第一次登录几乎必然停在
    /// <c>save Unicorn download: context deadline exceeded</c> —— 它内部 HTTP 客户端只等 2 分钟。
    /// </summary>
    private const string UnicornSha256 = "d8f9a89222ffa74493a1d47090e17f8e1db8ac171a3128c6a76a4ea09de11469";

    private static bool _unicornSeeded;

    private static void SeedUnicornRuntime()
    {
        if (_unicornSeeded) return;

        try
        {
            string cache = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string dir = Path.Combine(cache, "ipatool", "unicorn", UnicornVersion, UnicornSha256);
            string dest = Path.Combine(dir, "libunicorn.dll");

            if (File.Exists(dest) && new FileInfo(dest).Length > 1_000_000)
            {
                _unicornSeeded = true;
                return;
            }

            string? source = FindBundledFile("libunicorn.dll");
            if (source == null) return;

            Directory.CreateDirectory(dir);

            // 先写临时文件再改名：中途失败不会留下半截 DLL 让 ipatool 反复判定无效
            string tmp = dest + ".tmp";
            File.Copy(source, tmp, true);
            try { File.Move(tmp, dest, true); }
            catch { try { File.Delete(tmp); } catch { } }

            if (File.Exists(dest))
            {
                _unicornSeeded = true;
                App.Log($"已预置 Unicorn 运行时（{new FileInfo(dest).Length / 1024 / 1024} MB）");
            }
        }
        catch (Exception ex)
        {
            App.Log("预置 Unicorn 运行时失败: " + ex.Message);
        }
    }

    /// <summary>在应用目录（含开发期向上若干层）里找随包文件。</summary>
    private static string? FindBundledFile(string name)
    {
        var dirs = new List<string> { Path.Combine(AppContext.BaseDirectory, "Tools", "ipatool") };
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
                var path = Path.Combine(d, name);
                if (File.Exists(path)) return path;
            }
            catch { }
        }
        return null;
    }

    private static string? Locate()
    {
        // 随应用一起分发（见 csproj 的 Tools\ipatool 复制项）
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "Tools", "ipatool", "ipatool.exe"),
            Path.Combine(AppContext.BaseDirectory, "ipatool.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                         "iMag", "ipatool", "bin", "ipatool.exe"),
        };

        // 开发期从 bin 目录往上找：万一包里的复制项没生效，也不至于在调试时直接判「组件缺失」
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
                candidates.Add(Path.Combine(dir.FullName, "Tools", "ipatool", "ipatool.exe"));
        }
        catch { }

        foreach (var path in candidates)
        {
            try { if (File.Exists(path)) return path; } catch { }
        }
        return null;
    }

    public void RecheckAvailability()
    {
        ExecutablePath = Locate();
        SeedUnicornRuntime();
    }

    // ---------------------------------------------------------------- 会话

    /// <summary>当前是否已登录（读本地凭据，不联网）。</summary>
    public async Task<bool> HasSessionAsync(CancellationToken ct)
    {
        var r = await RunAsync(new[] { "auth", "info", "--format", "json" }, ct, null, 30_000);
        return r.ExitCode == 0 && r.StdOut.Contains("\"email\"", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 登录。首次登录会准备 SAP 组件与 Unicorn 运行时，官方提示就是要几分钟，
    /// 所以这里的超时给到 15 分钟 —— 短了会把「正在下载组件」误报成失败。
    /// </summary>
    public async Task<IpaToolResult> LoginAsync(string email, string password, string? code,
                                                Action<string>? onLine, CancellationToken ct)
    {
        // 先补 Apple 根证书：很多 Windows 里一棵 Apple 根证书都没有，Go 与 SChannel 都会
        // 判定 gsa.apple.com 的证书链不受信任，ipatool 于是去 www.apple.com 下载根证书
        // 做兜底 —— 国内这条路被 Apple Shield 挡成 403，登录就死在第一步。
        // 装好根证书后握手直接通过，那条兜底分支根本不会触发。
        await Task.Run(() =>
        {
            bool trusted = AppleRootTrust.Ensure();
            App.Log($"App Store 登录前检查：Apple 根证书 = {AppleRootTrust.Status}");
            if (trusted) AppleRootTrust.ProbeTls();
        }, ct);

        var args = new List<string> { "auth", "login", "-e", email, "-p", password, "--non-interactive" };
        if (!string.IsNullOrWhiteSpace(code)) { args.Add("--auth-code"); args.Add(code!.Trim()); }

        var r = await RunAsync(args, ct, onLine, 15 * 60_000);
        if (r.ExitCode == 0) return IpaToolResult.Success("已登录");

        // 两步验证：ipatool 会明确说需要验证码
        string all = (r.StdOut + "\n" + r.StdErr).ToLowerInvariant();
        if (all.Contains("2fa") || all.Contains("two-factor") || all.Contains("auth code") || all.Contains("authcode"))
            return IpaToolResult.NeedsCode(r.LastLine());

        return IpaToolResult.Failure(FriendlyError(r));
    }

    public async Task LogoutAsync(CancellationToken ct)
        => await RunAsync(new[] { "auth", "logout", "--non-interactive" }, ct, null, 30_000);

    /// <summary>
    /// 苹果证书链的自检与补齐。放在登录 / 取版本 / 下载之前各调一次：
    /// 首次会真的往证书库写，之后走缓存直接返回。永远不抛异常 —— 证书补不上
    /// 也不该让我们自己的流程断掉，真正失败时 ipatool 的日志会说话。
    /// </summary>
    private static async Task EnsureAppleTrustAsync()
    {
        try { await Task.Run(() => AppleRootTrust.Ensure()); }
        catch (Exception ex) { App.Log("Apple 根证书检查失败（忽略）: " + ex.Message); }
    }

    // ---------------------------------------------------------------- 版本

    public sealed record VersionEntry(string Version, string ExternalId, string ReleaseDate);

    /// <summary>列出该应用在 App Store 上仍可下载的全部版本（含当前版本）。</summary>
    public async Task<(IpaToolResult Result, List<VersionEntry> Versions)> ListVersionsAsync(
        string bundleId, CancellationToken ct)
    {
        await EnsureAppleTrustAsync();
        var r = await RunAsync(new[] { "list-versions", "-b", bundleId, "--format", "json", "--non-interactive" },
                               ct, null, 120_000);
        if (r.ExitCode != 0) return (IpaToolResult.Failure(FriendlyError(r)), new List<VersionEntry>());

        var list = ParseVersions(r.StdOut);
        return list.Count > 0
            ? (IpaToolResult.Success($"共 {list.Count} 个版本"), list)
            : (IpaToolResult.Failure("没有取到版本列表"), new List<VersionEntry>());
    }

    /// <summary>
    /// 从 ipatool 的 JSON 里取版本。不写死字段名：不同版本它的输出结构改过
    /// （有的是数组、有的包一层对象，键名在 externalVersionIdentifier / externalVersionId
    /// 之间也变过），所以递归收集「同时带版本号与外部版本标识」的对象。
    /// </summary>
    private static List<VersionEntry> ParseVersions(string json)
    {
        var result = new List<VersionEntry>();
        if (string.IsNullOrWhiteSpace(json)) return result;

        try
        {
            using var doc = JsonDocument.Parse(json);
            Walk(doc.RootElement, result);
        }
        catch (JsonException)
        {
            // 不是 JSON（个别版本会退回文本输出）：按行扫「版本号 + 数字」
            foreach (var line in json.Split('\n'))
            {
                var m = System.Text.RegularExpressions.Regex.Match(line, @"(\d+(?:\.\d+)+)\D+(\d{6,})");
                if (m.Success) result.Add(new VersionEntry(m.Groups[1].Value, m.Groups[2].Value, ""));
            }
        }

        // 去重（同一版本可能被上层与内层各命中一次）
        var seen = new HashSet<string>();
        return result.Where(v => seen.Add(v.ExternalId)).ToList();
    }

    private static void Walk(JsonElement el, List<VersionEntry> sink)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                string? ver = null, ext = null, date = "";
                foreach (var p in el.EnumerateObject())
                {
                    var name = p.Name.ToLowerInvariant();
                    if (p.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) continue;

                    string val = p.Value.ValueKind == JsonValueKind.Number
                        ? p.Value.GetRawText() : p.Value.GetString() ?? "";

                    if (name.Contains("externalversion")) ext = val;
                    else if (name == "version" || name.EndsWith("displayversion") || name == "shortversion")
                        ver = val;
                    else if (name.Contains("releasedate") || name.Contains("date")) date = val;
                }
                if (!string.IsNullOrEmpty(ver) && !string.IsNullOrEmpty(ext))
                    sink.Add(new VersionEntry(ver!, ext!, date));

                foreach (var p in el.EnumerateObject()) Walk(p.Value, sink);
                break;

            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray()) Walk(item, sink);
                break;
        }
    }

    // ---------------------------------------------------------------- 下载

    /// <summary>
    /// 下载指定版本（externalVersionId 为空 = 最新版）。返回落盘的 IPA 路径。
    ///
    /// <paramref name="purchase"/> 只在**免费应用**时传 true：那时 --purchase 只是把这个
    /// 免费应用记进账号的已购列表，不花钱。付费应用一律不传 —— 真会发起扣款，
    /// 这个决定必须由用户自己在 App Store 里做。
    /// </summary>
    public async Task<(IpaToolResult Result, string? Path)> DownloadAsync(
        string bundleId, string? externalVersionId, bool purchase, Action<string>? onLine, CancellationToken ct)
    {
        try { Directory.CreateDirectory(DownloadDir); } catch { }
        await EnsureAppleTrustAsync();

        string name = bundleId + (string.IsNullOrEmpty(externalVersionId) ? "" : "_" + externalVersionId) + ".ipa";
        string output = Path.Combine(DownloadDir, name);

        var args = new List<string> { "download", "-b", bundleId, "-o", output, "--non-interactive" };
        if (!string.IsNullOrEmpty(externalVersionId)) { args.Add("--external-version-id"); args.Add(externalVersionId!); }
        if (purchase) args.Add("--purchase");

        var r = await RunAsync(args, ct, onLine, 2 * 60 * 60_000);   // 大包可能几 GB

        if (ct.IsCancellationRequested) return (IpaToolResult.Failure("已取消"), null);
        if (r.ExitCode != 0) return (IpaToolResult.Failure(FriendlyError(r)), null);
        if (!File.Exists(output)) return (IpaToolResult.Failure("下载完成但没有找到文件"), null);

        long size = 0;
        try { size = new FileInfo(output).Length; } catch { }
        if (size < 1024) return (IpaToolResult.Failure("下载的文件不完整"), null);

        return (IpaToolResult.Success("已下载"), output);
    }

    // ---------------------------------------------------------------- 进程

    private sealed class RunResult
    {
        public int ExitCode;
        public string StdOut = "";
        public string StdErr = "";
        public bool TimedOut;
        public string LastLine() => FriendlyError(this);
    }

    /// <summary>
    /// 跑一次 ipatool。stdout / stderr 同时读，避免管道写满把子进程卡死
    /// （这是 Process 最常见的死锁：只读一个流，另一个流 64 KB 就满）。
    /// </summary>
    private async Task<RunResult> RunAsync(IEnumerable<string> args, CancellationToken ct,
                                           Action<string>? onLine, int timeoutMs)
    {
        var result = new RunResult();
        SeedUnicornRuntime();   // 上次可能因文件占用没写成，这次再试一遍
        if (!IsAvailable)
        {
            result.ExitCode = -1;
            result.StdErr = "未找到 ipatool 组件";
            return result;
        }

        try { Directory.CreateDirectory(HomeDir); } catch { }

        var psi = new ProcessStartInfo
        {
            FileName = ExecutablePath!,
            WorkingDirectory = HomeDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var a in args) psi.ArgumentList.Add(a);

        // 密钥环口令：不给的话非交互模式可能直接失败。随机生成一次，存在本机。
        psi.ArgumentList.Add("--keychain-passphrase");
        psi.ArgumentList.Add(EnsurePassphrase());

        // 组件缓存放在应用自己的目录里，卸载时一起清掉
        psi.Environment["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        using var proc = new Process { StartInfo = psi };
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stdout) stdout.AppendLine(e.Data);
            try { onLine?.Invoke(StripAnsi(e.Data)); } catch { }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stderr) stderr.AppendLine(e.Data);
            try { onLine?.Invoke(StripAnsi(e.Data)); } catch { }
        };
        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) => done.TrySetResult(true);

        try
        {
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            try { proc.StandardInput.Close(); } catch { }   // 绝不让它等 stdin

            using var timeout = new CancellationTokenSource(timeoutMs);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

            var finished = await Task.WhenAny(done.Task, Task.Delay(Timeout.Infinite, linked.Token));
            if (finished != done.Task)
            {
                result.TimedOut = !ct.IsCancellationRequested;
                try { proc.Kill(entireProcessTree: true); } catch { }
                if (!ct.IsCancellationRequested)
                    App.Log($"ipatool 超时（{timeoutMs / 1000}s）：{string.Join(' ', args)}");
            }

            try { await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            result.ExitCode = result.TimedOut ? -2 : SafeExitCode(proc);
        }
        catch (Exception ex)
        {
            result.ExitCode = -3;
            result.StdErr = ex.Message;
            App.Log("ipatool 启动失败: " + ex.Message);
        }

        lock (stdout) result.StdOut = stdout.ToString();
        lock (stderr) result.StdErr = stderr.ToString();
        return result;
    }

    private static int SafeExitCode(Process p)
    {
        try { return p.ExitCode; } catch { return -4; }
    }

    private static string EnsurePassphrase()
    {
        try
        {
            if (File.Exists(PassphrasePath))
            {
                var saved = File.ReadAllText(PassphrasePath).Trim();
                if (saved.Length >= 16) return saved;
            }

            var bytes = new byte[24];
            System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
            var pass = Convert.ToBase64String(bytes);
            Directory.CreateDirectory(HomeDir);
            File.WriteAllText(PassphrasePath, pass);
            return pass;
        }
        catch
        {
            return "imag-ipatool-local-keychain";
        }
    }

    /// <summary>
    /// ipatool 的输出带 ANSI 颜色（<c>ESC[90m</c> / <c>ESC[31m</c> …），
    /// 原样落盘的话日志里全是转义码（复制出来就是一串 <c>[90m</c>），先清掉。
    /// 顺带兜住已经被别的环节吃掉 ESC 字符、只剩 <c>[0m</c> 的情况。
    /// </summary>
    private static string StripAnsi(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        string r = System.Text.RegularExpressions.Regex.Replace(s, "\u001b\\[[0-9;?]*[A-Za-z]", "");
        if (r.IndexOf('\u001b') < 0)
            r = System.Text.RegularExpressions.Regex.Replace(r, @"\[[0-9]{1,2}m", "");
        return r;
    }

    /// <summary>
    /// 把 ipatool 的报错翻成用户能看懂的一句话。
    /// 原始输出一律只进日志 —— 界面不显示服务端与命令行原文。
    /// </summary>
    private static string FriendlyError(RunResult r)
    {
        string raw = (r.StdErr + "\n" + r.StdOut).Trim();
        try { if (raw.Length > 0) App.Log("ipatool: " + StripAnsi(raw).Replace("\n", " ")); } catch { }

        if (r.TimedOut) return "操作超时，请检查网络后重试。";
        if (raw.Length == 0) return "操作没有返回结果，请稍后重试。";

        string low = raw.ToLowerInvariant();
        if (low.Contains("unicorn") || low.Contains("anisette") || low.Contains("sap"))
            return "正在准备登录组件，网络较慢时首次可耗时数分钟，请重试一次。";
        // Apple 的根证书原本是 ipatool 每次登录都要拉一次的（现在登录前会由
        // AppleRootTrust 装进系统根库，正常不会走到这里）。真走到这里只能是网络问题。
        if (low.Contains("apple root") || low.Contains("provisioning root") || low.Contains("shield"))
            return "无法建立与 Apple 的安全连接，请稍后重试或更换网络。";
        if (low.Contains("invalid") && (low.Contains("email") || low.Contains("password")))
            return "Apple ID 或密码不正确。";
        if (low.Contains("2fa") || low.Contains("auth code")) return "需要两步验证码。";
        if (low.Contains("license") || low.Contains("purchase") || low.Contains("not purchased"))
            return "这个 Apple ID 还没有获取过该应用，请先在 App Store 里获取一次再下载。";
        if (low.Contains("not found") || low.Contains("no such app")) return "App Store 上找不到这个应用。";
        if (low.Contains("403") || low.Contains("204")) return "Apple 拒绝了这次请求，请稍后重试。";
        if (low.Contains("timeout") || low.Contains("deadline")) return "网络超时，请重试。";

        return "操作失败，请稍后重试。";
    }
}

public sealed class IpaToolResult
{
    public bool Ok { get; init; }
    public bool NeedTwoFactor { get; init; }
    public string Message { get; init; } = "";

    public static IpaToolResult Success(string m) => new() { Ok = true, Message = m };
    public static IpaToolResult Failure(string m) => new() { Ok = false, Message = m };
    public static IpaToolResult NeedsCode(string m) => new() { Ok = false, NeedTwoFactor = true, Message = m };
}
