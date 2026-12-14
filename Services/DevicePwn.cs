using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace iMag.Services;

/// <summary>
/// 把设备送进 pwned DFU —— 也就是让它接受未经 Apple 签名的 iBSS。
///
/// 两条路：
///   1. **原生 limera1n**（A4：8920 / 8922 / 8930）。算法在 <see cref="Limera1n"/> 里，
///      走 WinUSB 直接收发控制传输（见 <see cref="WinUsbDfu"/>），不需要任何外部程序。
///   2. **外部 ipwndfu**（A6 checkm8）。ipwndfu 是 GPL，这里只以子进程调用、不链接。
///      用户把便携 Python 与 ipwndfu 放进 <see cref="BundleRoot"/> 后即可一键触发。
///
/// 组件放这两个位置之一即可（前者随程序，后者在用户数据目录，重装应用不丢）：
///   &lt;程序目录&gt;\Tools\ramdisk\pwn\
///   %LOCALAPPDATA%\Packages\…\LocalState\pwn\
/// 目录里需要有：python27\python.exe、run_pwn.py、libusb-1.0.dll、ipwndfu\。
///
/// 机型与漏洞的对应：
///   A4  8920 / 8922 / 8930 → limera1n（原生）
///   A6  8950 / 8955 → checkm8（外部 ipwndfu）
///   A5  8942 / 8943 / 8945 → 无（checkm8 覆盖不到，需要 Arduino 硬件辅助）
/// </summary>
public static class DevicePwn
{
    public sealed class Result
    {
        public bool Ok { get; init; }
        public bool AlreadyPwned { get; init; }
        public string Exploit { get; init; } = "";
        /// <summary>子进程完整输出（只进日志）。</summary>
        public string Output { get; init; } = "";
        /// <summary>失败原因（中文，界面可直接显示）。</summary>
        public string Message { get; init; } = "";
    }

    /// <summary>机型 → 漏洞名。null 表示不支持。</summary>
    public static string? ExploitFor(string identifier) => identifier switch
    {
        "iPhone2,1" => "limera1n",                                 // iPhone 3GS（s5l8920）
        "iPod3,1" => "limera1n",                                    // iPod touch 3（s5l8922）
        // s5l8930 走原生 limera1n（2026-11-21 实测跑通）：关键是先量出 0x800
    // 数据阶段的时长，再把中止点定在它结束之前，然后用两次端口复位收尾。
    // SHAtter 留着当兜底（Python 组件在的话），不影响正常路径。
        "iPhone3,1" or "iPhone3,2" or "iPhone3,3" => "limera1n",     // iPhone 4
        "iPod4,1" => "limera1n",                                    // iPod touch 4
        "iPad1,1" => "limera1n",                                    // iPad（s5l8930）
        "iPhone5,1" or "iPhone5,2" => "checkm8",                   // iPhone 5（s5l8950）
        "iPhone5,3" or "iPhone5,4" => "checkm8",                   // iPhone 5c（s5l8955）
        "iPad3,4" or "iPad3,5" or "iPad3,6" => "checkm8",           // iPad 4（s5l8955）
        _ => null,
    };

    /// <summary>这条路是不是程序自己就能跑（不需要外部 ipwndfu）。</summary>
    public static bool IsNative(string identifier) => ExploitFor(identifier) is "limera1n" or "checkm8";

    /// <summary>机型 → 芯片型号（checkm8 组件按芯片存放）。</summary>
    public static string? ChipFor(string identifier) => identifier switch
    {
        // iPhone 5 与 iPhone 5c 同为 S5L8950（A6）
        "iPhone5,1" or "iPhone5,2" or "iPhone5,3" or "iPhone5,4" => "8950",
        // 只有 iPad 4 是 S5L8955（A6X）
        "iPad3,4" or "iPad3,5" or "iPad3,6" => "8955",
        _ => null,
    };

    /// <summary>A5 系列：checkm8 覆盖不到，需要 Arduino 之类的硬件辅助。</summary>
    public static bool NeedsHardware(string identifier) => identifier switch
    {
        "iPhone4,1" or "iPod5,1" or "iPad2,1" or "iPad2,2" or "iPad2,3" or "iPad2,4"
            or "iPad2,5" or "iPad2,6" or "iPad2,7"
            or "iPad3,1" or "iPad3,2" or "iPad3,3" => true,
        _ => false,
    };

    // ------------------------------------------------------------------ 组件位置

    /// <summary>
    /// 用户放 ipwndfu 的地方。程序目录优先，其次是用户数据目录（重装应用不丢）。
    /// 没有可用目录时返回 null。
    /// </summary>
    public static string? BundleRoot
    {
        get
        {
            foreach (var dir in Candidates())
            {
                if (File.Exists(Path.Combine(dir, "python27", "python.exe")) &&
                    File.Exists(Path.Combine(dir, "run_pwn.py")))
                    return dir;
            }
            return null;
        }
    }

    /// <summary>所有会被检查的目录（界面提示用第一个）。</summary>
    public static string[] Candidates()
    {
        string packaged;
        try { packaged = Path.GetFullPath(Path.Combine(RamdiskMakerService.ToolsDir, "..", "pwn")); }
        catch { packaged = ""; }

        string local = "";
        try { local = CacheRoot; }
        catch { }

        var list = new System.Collections.Generic.List<string> { packaged };
        if (!string.IsNullOrEmpty(local) && !string.Equals(local, packaged, StringComparison.OrdinalIgnoreCase))
            list.Add(local);
        return list.ToArray();
    }

    /// <summary>
    /// 组件解压目录。放在包数据目录里 —— 只有这里打包应用一定能写。
    /// （Python 2.7 在中文路径下读写没问题，实测过。）
    /// </summary>
    public static string CacheRoot
    {
        get
        {
            string dir = Path.Combine(ApplicationData.Current.LocalFolder.Path, "pwn");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>服务器上的组件包（约 12 MB，含便携 Python 2.7、ipwndfu、libusb）。</summary>
    private const string BundleUrl = "http://154.12.39.49:8090/dl/pwn/pwn.zip";

    /// <summary>
    /// 确保组件就绪：本地有就直接用，没有就从服务器下载并解压。
    /// 只在需要 checkm8（A6 及以上）时调用，A4 走原生 limera1n 不需要。
    /// </summary>
    public static async Task<(bool Ok, string Message)> EnsureBundleAsync(
        IProgress<string>? log, IProgress<double>? percent, CancellationToken ct)
    {
        if (BundleRoot != null) return (true, "组件已就绪");

        string root;
        try { root = CacheRoot; }
        catch (Exception ex) { return (false, "无法创建组件目录：" + ex.Message); }

        string parent = Path.GetDirectoryName(root) ?? root;
        string zip = Path.Combine(parent, "pwn.zip");
        string tmp = Path.Combine(parent, "pwn-tmp");

        try
        {
            long size = 0;
            try { size = new FileInfo(zip).Exists ? new FileInfo(zip).Length : 0; } catch { }

            if (size < 1024 * 1024)
            {
                log?.Report("正在下载组件…");
                DiagTracer.Trace("Pwn", "下载 " + BundleUrl);

                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
                using var resp = await http.GetAsync(BundleUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long total = resp.Content.Headers.ContentLength ?? 0;
                long got = 0;

                using (var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                using (var output = new FileStream(zip, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
                {
                    var buf = new byte[1 << 16];
                    while (true)
                    {
                        int n = await input.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
                        if (n <= 0) break;
                        await output.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                        got += n;
                        if (total > 0) percent?.Report((double)got / total);
                    }
                }

                DiagTracer.Trace("Pwn", $"下载完成 {got} 字节");
            }

            log?.Report("正在解压组件…");
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            ZipFile.ExtractToDirectory(zip, tmp);

            if (Directory.Exists(root)) Directory.Delete(root, true);
            Directory.Move(tmp, root);

            if (BundleRoot == null)
                return (false, "组件解压后仍不完整");

            return (true, "组件已就绪");
        }
        catch (OperationCanceledException) { return (false, "已取消"); }
        catch (Exception ex)
        {
            DiagTracer.Trace("Pwn", "组件下载/解压失败：" + ex.Message);
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
            return (false, "组件下载失败：" + ex.Message);
        }
    }

    /// <summary>组件是否齐全，缺哪个返回它的相对路径。</summary>
    public static string? CheckBundle(string root)
    {
        foreach (var rel in new[] { Path.Combine("python27", "python.exe"), "run_pwn.py",
                                    "run_shatter.py", "libusb-1.0.dll",
                                    Path.Combine("ipwndfu", "checkm8.py"),
                                    Path.Combine("ipwndfu", "SHAtter.py") })
        {
            if (!File.Exists(Path.Combine(root, rel))) return rel;
        }
        return null;
    }

    // ------------------------------------------------------------------ 执行

    /// <summary>
    /// 对当前处于 DFU 的设备执行漏洞利用。会阻塞，需在后台线程调用。
    /// 成功后设备进入 pwned DFU，可以发未签名的 iBSS。
    /// </summary>
    public static async Task<Result> RunAsync(
        string identifier, IProgress<string>? log, CancellationToken ct)
    {
        var exploit = ExploitFor(identifier);
        if (exploit == null)
        {
            return new Result
            {
                Message = NeedsHardware(identifier)
                    ? "这个机型（A5 系列）的漏洞需要额外的 Arduino 硬件辅助，本版本不支持"
                    : "这个机型不支持进入 pwned DFU",
            };
        }

        // s5l8930：SHAtter 要靠 Python 组件跑。组件没下载时退回原生 limera1n，
        // 虽然它在 Windows 上成功率低，但总比什么都不做强。
        if (exploit == "shatter" && BundleRoot == null)
        {
            DiagTracer.Trace("Pwn", $"{identifier} → 没有组件，退回原生 limera1n");
            var fallback = await Task.Run(() => Limera1n.Run(log, ct), ct).ConfigureAwait(false);
            return new Result
            {
                Ok = fallback.Ok,
                AlreadyPwned = fallback.AlreadyPwned,
                Exploit = "limera1n",
                Output = fallback.Detail,
                Message = fallback.Message,
            };
        }

        // A4 的 8920 / 8922 走原生 limera1n，不依赖任何外部组件
        if (exploit == "limera1n")
        {
            DiagTracer.Trace("Pwn", $"{identifier} → 原生 limera1n");
            var native = await Task.Run(() => Limera1n.Run(log, ct), ct).ConfigureAwait(false);
            if (native.Ok || BundleRoot == null || ct.IsCancellationRequested)
            {
                return new Result
                {
                    Ok = native.Ok,
                    AlreadyPwned = native.AlreadyPwned,
                    Exploit = exploit,
                    Output = native.Detail,
                    Message = native.Message,
                };
            }
            // 原生失败且机器上还放了 ipwndfu：再给外部实现一次机会
            DiagTracer.Trace("Pwn", "原生 limera1n 失败（" + native.Message + "），改用 ipwndfu 重试");
        }

        // A6 / A6X：走本地 imagpwn.exe（原生 checkm8，不再依赖 Python 组件）
        if (exploit == "checkm8")
        {
            DiagTracer.Trace("Pwn", $"{identifier} → 原生 checkm8");
            return await RunCheckm8Async(identifier, log, ct).ConfigureAwait(false);
        }

        var root = BundleRoot;
        if (root == null)
            return new Result { Exploit = exploit, Message = "没有找到漏洞利用组件" };

        var missing = CheckBundle(root);
        if (missing != null)
            return new Result { Exploit = exploit, Message = "组件不完整，缺少 " + missing };

        var stdoutSb = new StringBuilder();
        var stderrSb = new StringBuilder();
        string script = exploit == "shatter" ? "run_shatter.py" : "run_pwn.py";
        var psi = new ProcessStartInfo(Path.Combine(root, "python27", "python.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = root,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // -B 不写 .pyc（安装目录只读）；-u 不缓冲，进度能实时出来
            ArgumentList = { "-B", "-u", Path.Combine(root, script), "-p" },
        };
        psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        DiagTracer.Trace("Pwn", $"{identifier} → {exploit}，{psi.FileName} {script}");

        using var p = Process.Start(psi);
        if (p == null)
            return new Result { Exploit = exploit, Message = "无法启动 python.exe" };

        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            stdoutSb.AppendLine(e.Data);
            log?.Report(e.Data);
            DiagTracer.Trace("Pwn", e.Data);
        };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            stderrSb.AppendLine(e.Data);
            DiagTracer.Trace("Pwn", "stderr: " + e.Data);
        };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await p.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return new Result
            {
                Exploit = exploit, Output = stdoutSb.ToString(),
                Message = ct.IsCancellationRequested ? "已取消" : "漏洞利用超时（120 秒）",
            };
        }

        var output = stdoutSb.ToString();
        if (output.Contains("Device is now in pwned DFU Mode", StringComparison.Ordinal) ||
            output.Contains("already in pwned DFU Mode", StringComparison.Ordinal))
        {
            return new Result
            {
                Ok = true,
                AlreadyPwned = output.Contains("already in pwned DFU Mode", StringComparison.Ordinal),
                Exploit = exploit,
                Output = output,
            };
        }

        string msg;
        if (output.Contains("No Apple device in DFU Mode", StringComparison.Ordinal))
            msg = "没有找到 DFU 模式下的设备";
        else if (output.Contains("Exploit failed", StringComparison.Ordinal))
            msg = "漏洞利用没有成功，重新进 DFU 再试一次";
        else if (output.Contains("not supported", StringComparison.Ordinal) ||
                 output.Contains("not a compatible device", StringComparison.Ordinal))
            msg = "这个机型不在漏洞利用的覆盖范围内";
        else
            msg = "漏洞利用失败";

        if (stderrSb.Length > 0) DiagTracer.Trace("Pwn", "stderr 汇总：" + stderrSb.ToString().Trim());
        return new Result { Exploit = exploit, Output = output, Message = msg };
    }

    /// <summary>
    /// checkm8 的原生实现：从服务器取组件（静默）→ 跑 imagpwn.exe → 解析输出。
    /// 驱动由界面单独负责安装；这里只跑，不碰驱动。
    /// </summary>
    private static async Task<Result> RunCheckm8Async(
        string identifier, IProgress<string>? log, CancellationToken ct)
    {
        var chip = ChipFor(identifier);
        if (chip == null)
            return new Result { Exploit = "checkm8", Message = "这个机型不支持进入 pwned DFU" };

        var pkg = await PwnPackage.EnsureAsync(chip, log, ct).ConfigureAwait(false);
        if (!pkg.Ok)
            return new Result { Exploit = "checkm8", Message = pkg.Message };

        var exe = Path.Combine(pkg.Dir, "imagpwn.exe");
        var sb = new StringBuilder();
        var errSb = new StringBuilder();

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = pkg.Dir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "pwn", "1" },
        };

        DiagTracer.Trace("Pwn", $"checkm8 {identifier} chip={chip} → {exe}");

        Process? p;
        try
        {
            p = Process.Start(psi);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Pwn", $"启动 imagpwn 失败 → {ex.Message}");
            return new Result { Exploit = "checkm8", Message = "无法启动作业程序" };
        }
        if (p == null)
            return new Result { Exploit = "checkm8", Message = "无法启动作业程序" };

        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            sb.AppendLine(e.Data);
            log?.Report(e.Data);
            DiagTracer.Trace("Pwn", e.Data);
        };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            errSb.AppendLine(e.Data);
            DiagTracer.Trace("Pwn", "stderr: " + e.Data);
        };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await p.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return new Result
            {
                Exploit = "checkm8",
                Output = sb.ToString(),
                Message = ct.IsCancellationRequested ? "已取消" : "超时（180 秒）",
            };
        }

        var output = sb.ToString();
        if (errSb.Length > 0) DiagTracer.Trace("Pwn", "stderr 汇总：" + errSb.ToString().Trim());

        if (output.Contains("已经 pwned", StringComparison.Ordinal))
            return new Result { Ok = true, AlreadyPwned = true, Exploit = "checkm8", Output = output };

        if (output.Contains("PWND:[", StringComparison.Ordinal) ||
            output.Contains("OK: pwned", StringComparison.Ordinal))
            return new Result { Ok = true, Exploit = "checkm8", Output = output };

        string msg;
        if (output.Contains("驱动没有就绪", StringComparison.Ordinal) ||
            output.Contains("OPEN FAIL", StringComparison.Ordinal))
            msg = "需要先安装 USB 驱动";
        else if (output.Contains("不是 8942", StringComparison.Ordinal) ||
                 output.Contains("addr failed", StringComparison.Ordinal) ||
                 output.Contains("CPID:", StringComparison.Ordinal) == false)
            msg = "没有找到 DFU 模式下的设备";
        else
            msg = "没有成功，重新进 DFU 再试一次";

        return new Result { Exploit = "checkm8", Output = output, Message = msg };
    }

    /// <summary>没有组件时给界面看的一句话说明（只讲怎么做，不解释原理）。</summary>
    public static string Guide(string identifier)
    {
        if (NeedsHardware(identifier))
            return "这个机型的漏洞需要 Arduino 硬件辅助，请用 Legacy-iOS-Kit 之类的工具先进入 pwned DFU。";
        if (ExploitFor(identifier) == null)
            return "这个机型不在支持范围内。";
        if (IsNative(identifier))
            return "这一台可以直接点「进入 pwned DFU」。如果提示找不到设备，先把 DFU 设备的驱动换一次（见下方 USB 驱动说明）。";
        if (ExploitFor(identifier) == "shatter")
            return "这一台走 SHAtter，需要漏洞利用组件。首次点「进入 pwned DFU」会自动从服务器补全，之后就能一键完成。";
        return "这一台需要 checkm8。把 ipwndfu 与便携 Python 放进程序目录的 Tools\\ramdisk\\pwn 后，这里就能一键完成。";
    }
}
