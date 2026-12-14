using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services.Signing;

/// <summary>一套 anisette 头。Apple 用它判断「这台设备可不可信」，也是一次性口令的载体。</summary>
public sealed class AnisetteHeaders
{
    /// <summary>一次性口令，对应 X-Apple-I-MD。每次请求都要换新的，不能复用。</summary>
    public string OneTimePassword { get; init; } = "";

    /// <summary>机器 ID，对应 X-Apple-I-MD-M。同一台机器上稳定不变。</summary>
    public string MachineId { get; init; } = "";

    /// <summary>本机用户 ID，对应 X-Apple-I-MD-LU。</summary>
    public string LocalUserId { get; init; } = "";

    /// <summary>路由信息，对应 X-Apple-I-MD-RINFO。17106176 = Windows / iCloud for Windows。</summary>
    public string RoutingInfo { get; init; } = "";

    /// <summary>设备标识，对应 X-Mme-Device-Id。</summary>
    public string DeviceId { get; init; } = "";

    /// <summary>序列号，对应 X-Apple-I-SRL-NO。</summary>
    public string SerialNumber { get; init; } = "";

    public string ClientTime { get; init; } = "";
    public string TimeZone { get; init; } = "";
    public string Locale { get; init; } = "";

    /// <summary>声明给 Apple 的客户端身份。必须与 anisette 数据的来源设备一致，否则会被拒。</summary>
    public string ClientInfo { get; init; } = "";

    /// <summary>与 ClientInfo 配套的 UA。Apple 2026-10 起会校验这两者的一致性。</summary>
    public string UserAgent => "com.apple.AuthKitWin/1 (com.apple.iCloud/7.17)";

    public bool IsComplete =>
        OneTimePassword.Length > 0 && MachineId.Length > 0 && DeviceId.Length > 0;
}

/// <summary>
/// anisette 数据来源。抽成接口是为了将来能替换：
/// 现在用 Apple 官方运行时（随 iTunes 分发的 CoreADI / AOSKit），
/// 以后如果有别的方式，实现一个新的即可，上层不用改。
/// </summary>
public interface IAnisetteProvider
{
    /// <summary>本机是否具备生成条件（运行时目录是否齐全）。</summary>
    bool IsAvailable { get; }

    /// <summary>取一套新的头。每次调用都是一次性口令，**不能缓存复用**。</summary>
    Task<AnisetteHeaders> GetAsync(CancellationToken ct = default);
}

/// <summary>
/// 用 Apple 自家的 CoreADI 运行时生成 anisette。
///
/// 原理：Apple 的 Windows 版 iTunes 带一套 objc / Foundation / CoreADI / AOSKit，
/// 其中 AOSKit 的 [AOSUtilities retrieveOTPHeadersForDSID:] 会为本机产出一套
/// anisette 头。这是 Apple 自己实现的，2026-10 那轮「封杀 anisette」针对的是
/// 开源实现里的算法伪造，不影响它。
///
/// 外层那支 Anisette.exe 只做三件事：加载运行时 → 调上面那个方法 → 把结果打成
/// JSON 打到 stdout。它按**自己所在目录**找依赖，所以 AppleADI 目录里的文件
/// 必须整组同目录，不能拆开放。
/// </summary>
public sealed class AppleAdiAnisetteProvider : IAnisetteProvider
{
    private readonly string _exePath;
    private static readonly object CopyGate = new();

    public AppleAdiAnisetteProvider()
        : this(ResolveWritableExe())
    {
    }

    public AppleAdiAnisetteProvider(string exePath)
    {
        _exePath = exePath;
    }

    public bool IsAvailable => File.Exists(_exePath);

    /// <summary>
    /// 返回一个**可写**目录里的 Anisette.exe。
    ///
    /// MSIX 的安装目录（C:\Program Files\WindowsApps\...）是只读的，而这个程序
    /// 首次运行要往同目录的 adi\ 里写设备身份数据（实测：adi 为空时会现场生成
    /// adi-xxxx.pb），在只读目录里会直接失败。所以打包进包里的那份只当作源，
    /// 第一次用到时整组复制到 %LOCALAPPDATA%\iMag\AppleADI，之后从那里启动。
    ///
    /// 用 Anisette.exe 的写入时间做版本戳：包的更新换代后自动重新复制。
    /// </summary>
    private static string ResolveWritableExe()
    {
        string srcDir = Path.Combine(AppContext.BaseDirectory, "AppleADI");
        string srcExe = Path.Combine(srcDir, "Anisette.exe");

        // 开发期直接跑 bin 目录时可以原地用，不必多占 84MB
        if (!IsUnderReadOnlyPackage())
            return srcExe;

        string dstDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "iMag", "AppleADI");
        string dstExe = Path.Combine(dstDir, "Anisette.exe");
        string stamp = Path.Combine(dstDir, ".stamp");

        string want = File.Exists(srcExe)
            ? File.GetLastWriteTimeUtc(srcExe).Ticks.ToString()
            : "";

        if (File.Exists(dstExe) && File.Exists(stamp) && File.ReadAllText(stamp).Trim() == want)
            return dstExe;

        lock (CopyGate)
        {
            if (File.Exists(dstExe) && File.Exists(stamp) && File.ReadAllText(stamp).Trim() == want)
                return dstExe;

            try
            {
                if (Directory.Exists(dstDir)) Directory.Delete(dstDir, recursive: true);
                CopyTree(srcDir, dstDir);
                File.WriteAllText(stamp, want);
            }
            catch (IOException)
            {
                // 另一个实例正在复制：等一下让它完成
                for (int i = 0; i < 50 && !File.Exists(dstExe); i++)
                    Thread.Sleep(100);
            }
        }

        return dstExe;
    }

    /// <summary>是不是从 MSIX / Program Files 这类只读位置运行的。</summary>
    private static bool IsUnderReadOnlyPackage()
    {
        string baseDir = AppContext.BaseDirectory;
        return baseDir.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
            || baseDir.Contains(@"\Program Files", StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string dir in Directory.EnumerateDirectories(src, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(src, dst, StringComparison.OrdinalIgnoreCase));

        foreach (string file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            string target = file.Replace(src, dst, StringComparison.OrdinalIgnoreCase);
            File.Copy(file, target, overwrite: true);
            // 包里带出来的文件是只读的，复制后要放开，否则它写不了 adi\
            File.SetAttributes(target, FileAttributes.Normal);
        }
    }

    public async Task<AnisetteHeaders> GetAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_exePath))
            throw new InvalidOperationException($"缺少 Apple ADI 运行时：{_exePath}");

        var psi = new ProcessStartInfo
        {
            FileName = _exePath,
            // 必须切到它自己的目录：CoreADI / AOSKit 是按当前目录找 adi\ 数据的
            WorkingDirectory = Path.GetDirectoryName(_exePath)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 Apple ADI 运行时");

        string stdout = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        string stderr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);

        // 首次调用要现场 provision 设备凭证，慢一点；正常一秒内
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* 已经退出 */ }
            throw new TimeoutException("Apple ADI 运行时 30 秒没有返回（首次 provision 可能被网络挡住）");
        }

        stdout = stdout.Trim();
        if (!stdout.StartsWith('{'))
        {
            string detail = stderr.Trim();
            if (detail.Length == 0) detail = stdout.Length > 0 ? stdout : $"退出码 {proc.ExitCode}";
            throw new InvalidOperationException($"Apple ADI 运行时没有产出数据：{detail}");
        }

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;

        string Pick(string key) =>
            root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? ""
                : "";

        // 运行时同时输出新旧两种键名（X-Apple-MD / X-Apple-I-MD），新名字优先
        string oneTime = Pick("X-Apple-I-MD");
        if (oneTime.Length == 0) oneTime = Pick("X-Apple-MD");

        string machine = Pick("X-Apple-I-MD-M");
        if (machine.Length == 0) machine = Pick("X-Apple-MD-M");

        var headers = new AnisetteHeaders
        {
            OneTimePassword = oneTime,
            MachineId = machine,
            LocalUserId = Pick("X-Apple-I-MD-LU"),
            RoutingInfo = Pick("X-Apple-I-MD-RINFO"),
            DeviceId = Pick("X-Mme-Device-Id"),
            SerialNumber = Pick("X-Apple-I-SRL-NO"),
            ClientTime = Pick("X-Apple-I-Client-Time"),
            TimeZone = Pick("X-Apple-I-TimeZone"),
            Locale = Pick("X-Apple-Locale"),
            ClientInfo = Pick("X-MMe-Client-Info"),
        };

        if (!headers.IsComplete)
            throw new InvalidOperationException("Apple ADI 运行时返回的字段不完整（设备身份可能未被 provision）");

        return headers;
    }
}
