using System;
using System.Collections.Generic;
using System.Diagnostics;

using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 把制作好的引导文件组送进设备并启动 ramdisk。
///
/// 全程用随包的 irecovery.exe（libirecovery）：
///   irecovery -q       查设备状态（CPID / ECID / PWND / 模式）
///   irecovery -f FILE  发文件
///   irecovery -c CMD   在设备上执行命令（bootx 启动内核）
///
/// 时序（与 32bit-SSH-Ramdisk-Helper 的 boot.sh 一致）：
///   pwned DFU → iBSS → 等设备以 recovery 模式重新枚举
///             → iBEC → 等重新枚举
///             → ramdisk.dmg → devicetree → kernelcache → bootx
///
/// 每发一个文件设备都会重置 USB，所以每一步之后都要轮询到设备回来再继续，
/// 固定 sleep 在不同机器上不够稳。
/// </summary>
public static class RamdiskBoot
{
    /// <summary>设备当前在引导链上的状态。</summary>
    public sealed class State
    {
        public bool Present { get; init; }
        /// <summary>DFU / Recovery / ""（未知）。</summary>
        public string Mode { get; init; } = "";
        public string Cpid { get; init; } = "";
        public string Ecid { get; init; } = "";
        /// <summary>已经过漏洞利用（serial 里带 PWND:[]）。</summary>
        public bool Pwned { get; init; }
        /// <summary>驱动是否就绪（能真正收发数据）。苹果驱动占用时为 false。</summary>
        public bool DriverReady { get; init; }
        /// <summary>原始输出（只进日志）。</summary>
        public string Raw { get; init; } = "";
    }

    /// <summary>
    /// 用 Tools\ramdisk\ir\ 里那份 irecovery（307KB build）。
    /// 随包 bin 目录里那份（982KB）在 Windows 上 -f 会静默无效：
    /// 退出码 0、没有任何输出，设备也不动 —— 这是之前"以为 irecovery 是空实现"的根源。
    /// 两份二进制必须分开存放，各自带自己的 DLL，不能混目录。
    /// </summary>
    private static string Irecovery
        => Path.GetFullPath(Path.Combine(RamdiskMakerService.ToolsDir, "..", "ir", "irecovery.exe"));

    // ------------------------------------------------------------------ 查询

    /// <summary>
    /// 查询当前设备状态。
    ///
    /// 先用 WinUSB 枚举：这一步只读设备路径，不需要能打开设备，
    /// 所以设备绑着苹果自带驱动时也能认出「它在 DFU / 已经 pwned」，
    /// 界面据此提示去换驱动，而不是傻等 irecovery 报「找不到设备」。
    /// 枚举不到再退回 irecovery（标准 WinUSB 驱动下能看到 Recovery 的更多细节）。
    /// </summary>
    public static Task<State> QueryAsync(CancellationToken ct)
    {
        try
        {
            var list = WinUsbDfu.Enumerate();
            if (list.Count > 0)
            {
                var d = list[0];
                bool canOpen;
                using (var probe = WinUsbDfu.Session.Open(d, out _)) canOpen = probe != null;

                return Task.FromResult(new State
                {
                    Present = true,
                    Mode = d.Mode,
                    Cpid = Field(d.InstanceId, "CPID:"),
                    Ecid = Field(d.InstanceId, "ECID:"),
                    Pwned = d.Pwned,
                    DriverReady = canOpen,
                    Raw = d.InstanceId,
                });
            }
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Boot", "WinUSB 枚举失败：" + ex.Message);
        }

        return QueryByIrecoveryAsync(ct);
    }

    private static async Task<State> QueryByIrecoveryAsync(CancellationToken ct)
    {
        // -q 一次就够：它同时给出 MODE / CPID / ECID / PWND，不必再起一个 -m 进程
        var (code, stdout, _) = await RunAsync("-q", ct).ConfigureAwait(false);
        if (code != 0) return new State { Present = false };

        string mode = "", cpid = "", ecid = "";
        bool pwned = false;
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim().ToUpperInvariant();
            var val = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "MODE": mode = val; break;
                case "CPID": cpid = val; break;
                case "ECID": ecid = val; break;
                case "PWND": pwned = val.Length > 0; break;
            }
        }

        return new State
        {
            Present = true,
            Mode = mode,
            Cpid = cpid,
            Ecid = ecid,
            Pwned = pwned,
            DriverReady = true,
            Raw = stdout,
        };
    }

    /// <summary>从 InstanceId 里取 "CPID:8930" / "ECID:000..." 这类字段。</summary>
    private static string Field(string instanceId, string key)
    {
        int at = instanceId.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return "";
        int start = at + key.Length;
        int end = start;
        while (end < instanceId.Length && instanceId[end] != ']' && instanceId[end] != '_') end++;
        return instanceId[start..end];
    }

    /// <summary>轮询到设备出现（或超时）。mode 传空表示任意模式。</summary>
    public static async Task<State?> WaitAsync(
        string wantMode, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var st = await QueryAsync(ct).ConfigureAwait(false);
            if (st.Present &&
                (wantMode.Length == 0 || st.Mode.Equals(wantMode, StringComparison.OrdinalIgnoreCase)))
                return st;
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
        return null;
    }

    // ------------------------------------------------------------------ 发送

    /// <summary>发一个文件到 DFU 设备。失败会重试一次（USB 偶发忙）。</summary>
    /// <param name="notifyFinished">
    /// 除了极少数整块刚好对齐的情况，一律传 true：零长度 DNLOAD 是「发完了」的信号，
    /// 不发设备就停在 state=5 不动，iBSS / iBEC 也一样（实测漏了这一步等于白发）。
    /// </param>
    public static async Task<bool> SendAsync(
        string path, bool notifyFinished, IProgress<double>? progress, CancellationToken ct,
        bool resetExpected = false)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("引导文件不存在", path);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var (ok, message) = await AppleDfu.SendFileAsync(path, notifyFinished, progress, ct, resetExpected)
                .ConfigureAwait(false);
            if (ok)
            {
                DiagTracer.Trace("Boot", $"已发送 {Path.GetFileName(path)}");
                return true;
            }

            DiagTracer.Trace("Boot", $"发送 {Path.GetFileName(path)} 失败：{message}");
            await Task.Delay(600, ct).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>在设备上执行一条命令（如 bootx）。</summary>
    /// <summary>
    /// 发一条 iBoot 命令（devicetree / ramdisk / bootx / reboot）。
    ///
    /// 必须和发文件走同一条通道（irecovery），不能再用自研的 AppleDfu ——
    /// 自研那条要自己打开设备，在设备已被 irecovery 接管的状态下会一直卡住，
    /// 表现就是"日志停在 -f devicetree 之后不动了"。
    /// </summary>
    public static async Task<bool> CommandAsync(
        string command, CancellationToken ct, IProgress<string>? log = null)
    {
        var (code, stdout, stderr) = await RunAsync($"-c {Quote(command)}", ct).ConfigureAwait(false);

        // 命令只有几条，一律报出来：iBoot 拒绝某条命令时只会在这里说话，
        // 不报的话现场就只剩"停在紫屏"这种无从下手的信息。
        log?.Report($"irecovery -c {command} → {code}");
        foreach (var line in TailLines(stdout, stderr, 2)) log?.Report(line);
        DiagTracer.Trace("Boot", $"命令 {command} → {code}");
        return code == 0;
    }

    // ------------------------------------------------------------------ 主流程

    /// <summary>
    /// 完整启动流程。dir 里应有 iBSS / iBEC / ramdisk.dmg / devicetree / kernelcache。
    /// 调用方需保证设备已在 pwned DFU（先跑 DevicePwn）。
    /// </summary>
    public static async Task<bool> BootAsync(
        string dir, IProgress<string>? log, CancellationToken ct)
    {
        void Step(string text)
        {
            log?.Report(text);
            DiagTracer.Trace("Boot", text);
        }

        // 每 5% 报一次，长文件才有"在动"的反馈；太密刷屏，太疏看不出进展
        IProgress<double> PctFor(string label)
        {
            int last = -1;
            return new Progress<double>(p =>
            {
                int v = (int)Math.Round(p * 100);
                if (v < 0) v = 0; else if (v > 100) v = 100;
                if (v == 100 || v - last >= 5)
                {
                    last = v;
                    log?.Report($"{label}  {v}%");
                }
            });
        }

        IsBooting = true;
        var state = await QueryAsync(ct).ConfigureAwait(false);
        if (!state.Present)
            throw new InvalidOperationException("没有检测到处于 DFU 模式的设备");
        if (!state.Pwned)
            throw new InvalidOperationException("设备还没有进入 pwned DFU");

        // 发送一律走随包的 irecovery.exe。这是唯一被完整验证过的通道：
        //   iBSS → iBEC → bgcolor → devicetree → ramdisk → bootx
        // 自研发送从来没有真正跑通过（一直卡在驱动/复位），不再使用。
        // 注意：irecovery 依赖 libusb，驱动必须是 i4Tools 装的那套；被换坏时它会报
        // "Unable to connect"，那是驱动的问题，不是 irecovery 的问题。
        try
        {
            return await BootByIrecoveryAsync(dir, log, ct).ConfigureAwait(false);
        }
        finally
        {
            IsBooting = false;
        }

        // iBSS：发完停在 dfuMANIFEST-WAIT-RESET(8)，必须复位端口设备才会跳去执行
        Step("发送 iBSS");
        if (!await SendAsync(Path.Combine(dir, "iBSS"), true, PctFor("发送 iBSS"), ct, resetExpected: true).ConfigureAwait(false))
            return false;

        Step("复位端口，执行 iBSS");
        // 优先真正的总线复位；libusb 不可用时退回 PnP 节点重启
        if (!DfuDriver.UsbReset(0x1227)) DfuDriver.PortReset(state.Raw);
        if (await WaitAsync("Recovery", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false) is not { } afterBss)
        {
            Step("设备没有回到 recovery 模式");
            return false;
        }

        // iBEC：同样要复位才执行，执行后再次以 recovery 模式枚举
        Step("发送 iBEC");
        if (!await SendAsync(Path.Combine(dir, "iBEC"), true, PctFor("发送 iBEC"), ct, resetExpected: true).ConfigureAwait(false))
            return false;

        Step("复位端口，执行 iBEC");
        if (!DfuDriver.UsbReset(0x1281)) DfuDriver.PortReset(afterBss.Raw);
        if (await WaitAsync("Recovery", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false) == null)
        {
            Step("iBEC 之后设备没有回来");
            return false;
        }

        // ramdisk + 设备树 + 内核
        foreach (var (file, label) in new[]
                 {
                     ("ramdisk.dmg", "发送 ramdisk"),
                     ("devicetree", "发送设备树"),
                     ("kernelcache", "发送内核"),
                 })
        {
            Step(label);

            // 每 5% 往界面报一次，长文件（ramdisk 30MB）才有"在动"的反馈；
            // 太密会刷屏，太疏又看不出进度。
            var pct = PctFor(label);
            if (!await SendAsync(Path.Combine(dir, file), true, pct, ct).ConfigureAwait(false))
                return false;
        }

        Step("启动内核");
        bool booted = await CommandAsync("bootx", ct, log).ConfigureAwait(false);
        if (booted) LastBootAt = DateTimeOffset.Now;
        return booted;
    }

    /// <summary>
    /// 边跑边把 irecovery 的输出送到界面。
    /// 它用 \r 刷新进度条（不换行），所以这里自己按 \r 和 \n 切分，
    /// 每收到一段就报一次，卡在哪一步能当场看见。
    /// </summary>
    private static async Task<int> RunStreamingAsync(
        string args, Action<string> onLine, CancellationToken ct, string? exe = null)
    {
        var psi = new ProcessStartInfo(exe ?? Irecovery)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in SplitArgs(args)) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi);
        if (p == null) return -1;

        try
        {
            async Task Pump(StreamReader reader)
            {
                var buffer = new char[2048];
                var rest = new StringBuilder();
                while (true)
                {
                    int n = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                    if (n <= 0) break;

                    for (int i = 0; i < n; i++)
                    {
                        char c = buffer[i];
                        if (c == '\r' || c == '\n')
                        {
                            var line = rest.ToString().TrimEnd();
                            rest.Clear();
                            if (line.Length > 0) onLine(line);
                        }
                        else rest.Append(c);
                    }
                }
                var tail = rest.ToString().TrimEnd();
                if (tail.Length > 0) onLine(tail);
            }

            await Task.WhenAll(Pump(p.StandardOutput), Pump(p.StandardError)).ConfigureAwait(false);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            return p.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(true); } catch { }
            throw;
        }
    }

    /// <summary>取输出的最后几行（失败时用，足够定位又不刷屏）。</summary>
    private static IEnumerable<string> TailLines(string stdout, string stderr, int count)
    {
        var lines = Tidy(stdout, stderr).ToList();
        return lines.Count <= count ? lines : lines.Skip(lines.Count - count);
    }

    /// <summary>把进程输出整理成可读行：\r 拆行、去空行、去重相邻重复。</summary>
    private static IEnumerable<string> Tidy(string stdout, string stderr)
    {
        var raw = (stdout ?? "") + "\n" + (stderr ?? "");
        string? prev = null;
        foreach (var piece in raw.Replace("\r", "\n").Split('\n'))
        {
            var line = piece.TrimEnd();
            if (line.Length == 0 || line == prev) continue;
            prev = line;
            yield return line;
        }
    }

    /// <summary>
    /// 用随包的 primepwn.exe 做漏洞利用。
    ///
    /// 为什么不用自研的 limera1n：自研那条依赖 libusbK 才能跟设备握手，
    /// 而这套环境里 primepwn 一直可用、也不需要额外驱动。既然有验证通的，
    /// 就不该再维护一条没跑通过的路。
    ///
    /// 判定成功不看退出码（primepwn 的返回码不可靠），而是事后用 irecovery 查 PWND。
    /// </summary>
    public static async Task<bool> PwnAsync(IProgress<string>? log, CancellationToken ct)
    {
        // primepwn 是 msys 程序，和 irecovery 混在一起会因 DLL 版本冲突崩溃，
        // 所以单独放在 Tools\ramdisk\pwn\ 里，整套依赖一起带。
        var exe = Path.GetFullPath(Path.Combine(RamdiskMakerService.ToolsDir, "..", "pwn", "primepwn.exe"));
        if (!File.Exists(exe))
        {
            log?.Report("缺少 primepwn.exe");
            return false;
        }

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            log?.Report($"primepwn 第 {attempt} 次");

            try
            {
                await RunStreamingAsync("", line => log?.Report(line), ct, exe).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                DiagTracer.Trace("Pwn", "primepwn 异常: " + ex.Message);
            }

            var st = await QueryAsync(ct).ConfigureAwait(false);
            if (st.Present && st.Pwned)
            {
                log?.Report("已进入 pwned DFU");
                return true;
            }
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>
    /// 用随包 irecovery 完成整个引导。命令顺序与开发环境完全一致，不做任何"优化"。
    /// </summary>
    private static async Task<bool> BootByIrecoveryAsync(
        string dir, IProgress<string>? log, CancellationToken ct)
    {
        void Step(string t)
        {
            log?.Report(t);
            DiagTracer.Trace("Boot", t);
        }

        async Task<bool> Send(string name, string label)
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) { Step($"缺少 {name}"); return false; }

            Step($"发送 {label}");

            // 不逐行转发进度：一次引导几百行，会把界面刷爆且没有信息量。
            var (code, stdout, stderr) = await RunAsync($"-f {Quote(path)}", ct).ConfigureAwait(false);
            if (code != 0)
            {
                log?.Report($"irecovery -f {name} 退出码 {code}");
                foreach (var line in TailLines(stdout, stderr, 3)) log?.Report(line);
                return false;
            }
            return true;
        }

        // 1) iBSS：发完设备会重新枚举成 Recovery（iBSS 在跑）
        if (!await Send("iBSS", "发送 iBSS").ConfigureAwait(false)) return false;

        // iBSS 起来后设备**仍是 DFU 形态**（PID 1227），不是 Recovery：
        //   4.3.5 的 iBSS 才是 1281，6.x 的一律 1227。
        // 所以这里只等"设备重新出现在总线上"，不判模式 —— 开发环境就是 sleep 2 后直接往下发。
        Step("等待 iBSS 运行");
        bool back = false;
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(1200, ct).ConfigureAwait(false);
            var s2 = await QueryAsync(ct).ConfigureAwait(false);
            if (s2.Present)
            {
                back = true;
                Step($"iBSS 已运行（{s2.Mode}）");
                break;
            }
        }
        if (!back)
        {
            Step("iBSS 之后设备没有回来");
            return false;
        }

        // 2) iBEC
        if (!await Send("iBEC", "发送 iBEC").ConfigureAwait(false)) return false;
        if (await WaitAsync("Recovery", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false) == null)
        {
            Step("iBEC 之后设备没有回来");
            return false;
        }
        Step("iBEC 已运行");

        // 3) 背景色（纯视觉，失败不影响流程）
        await RunAsync("-c \"bgcolor 160 32 240\"", ct).ConfigureAwait(false);

        // 4) 设备树 → ramdisk → 内核
        if (!await Send("devicetree", "发送设备树").ConfigureAwait(false)) return false;
        await CommandAsync("devicetree", ct, log).ConfigureAwait(false);

        if (!await Send("ramdisk.dmg", "发送 ramdisk").ConfigureAwait(false)) return false;
        await CommandAsync("ramdisk", ct, log).ConfigureAwait(false);

        if (!await Send("kernelcache", "发送内核").ConfigureAwait(false)) return false;

        Step("启动内核");
        bool booted = await CommandAsync("bootx", ct, log).ConfigureAwait(false);
        if (booted) LastBootAt = DateTimeOffset.Now;
        return booted;
    }

    /// <summary>
    /// 最近一次成功引导 ramdisk 的时间。界面用它判断「设备现在是不是停在 Ramdisk 里」。
    /// 重启设备后这个时间就不再代表现状了（重启会回到正常系统），所以调用方要带时间窗口判断。
    /// </summary>
    public static DateTimeOffset? LastBootAt { get; private set; }

    /// <summary>
    /// 引导进行中。界面据此**不要**自动跳到恢复模式页 ——
    /// 设备在 iBSS/iBEC 阶段会反复重枚举，一被跳走日志就看不见了，没法判断卡在哪。
    /// </summary>
    public static bool IsBooting { get; private set; }

    /// <summary>
    /// 同步探测"总线上有没有 DFU 设备"。给界面用：
    /// DFU 设备不在 usbmux 里，只看 usbmux 会误判成"没有设备"，把工具入口也锁死。
    /// 只读枚举，不打开设备，毫秒级返回。
    /// </summary>
    public static bool HasDfuDevice()
    {
        try { return WinUsbDfu.Enumerate().Count > 0; }
        catch { return false; }
    }

    // ------------------------------------------------------------------ 进程

    private static string Quote(string s) => "\"" + s + "\"";

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(
        string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Irecovery)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in SplitArgs(args)) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi);
        if (p == null) return (-1, "", "无法启动 irecovery.exe");

        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await p.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(); } catch { }
            return (-1, "", "irecovery 超时");
        }

        return (p.ExitCode,
                await outTask.ConfigureAwait(false),
                await errTask.ConfigureAwait(false));
    }

    /// <summary>按空格切参数，支持半角双引号包住带空格的路径。</summary>
    private static List<string> SplitArgs(string s)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        bool inQuote = false;
        foreach (var c in s)
        {
            if (c == '"') { inQuote = !inQuote; continue; }
            if (char.IsWhiteSpace(c) && !inQuote)
            {
                if (sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(c);
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }
}
