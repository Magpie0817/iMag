using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services.Drivers;

/// <summary>
/// 一个可静默安装的 Apple 组件安装包。
/// 地址全部来自 Apple 自己的 CDN（swcdn.apple.com，Apple Software Update 用的同一批文件），
/// 不经过任何第三方镜像。可用 <c>%LOCALAPPDATA%\iMag\Drivers\catalog.json</c> 覆盖（见 <see cref="AppleDriverCatalog"/>）。
/// </summary>
public sealed class AppleDriverPackage
{
    public string Key { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Url { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public string Version { get; init; } = "";
    public string UpgradeCode { get; init; } = "";
    public AppleDriverKind Kind { get; init; }
}

/// <summary>
/// 安装包清单。
///
/// 为什么写死版本而不是每次去抓最新：Apple 没有公开「组件单独下载」的接口，
/// 能拿到的只是 winget 里登记过的、由 Apple CDN 托管的固定地址。
/// 这些包版本旧一点没关系（AAS 8.7 / AMDS 19.4 已经能覆盖 Windows 10/11 全系），
/// 真正需要更新的场景是「用户已装更新版本」——那种情况我们不会降级。
///
/// 覆盖方式（不重新发版也能换源）：
///   %LOCALAPPDATA%\iMag\Drivers\catalog.json
///   { "packages": [ { "key": "amds64", "url": "https://...", "sha256": "...", "version": "20.0.1.47" } ] }
/// </summary>
public static class AppleDriverCatalog
{
    public static readonly AppleDriverPackage AppSupport32 = new()
    {
        Key = "aas32",
        DisplayName = "Apple 应用程序支持 (32 位)",
        FileName = "AppleApplicationSupport.msi",
        Url = "https://swcdn.apple.com/content/downloads/10/18/001-39937/dz6g4cuaimcy970bgm6zpq3hp1idkcntcg/AppleApplicationSupport.msi",
        Sha256 = "5E3930E4BF91EBA90DA6769CF336184FB3D5D4303E5E9E3C3DC81E6EBD407546",
        Version = "8.7",
        UpgradeCode = "{529316F8-601C-48AB-BAF6-D9E09938D8D3}",
        Kind = AppleDriverKind.ApplicationSupport32,
    };

    public static readonly AppleDriverPackage AppSupport64 = new()
    {
        Key = "aas64",
        DisplayName = "Apple 应用程序支持 (64 位)",
        FileName = "AppleApplicationSupport64.msi",
        Url = "https://swcdn.apple.com/content/downloads/63/47/001-39934/955xl2euy0wb5j2z4oddbbd39ln1sthedn/AppleApplicationSupport64.msi",
        Sha256 = "689ED5E577E8B0F4EC27DFDDF2E561A3D2B6AA1A8B9116D7C92DF0E2EF6FC369",
        Version = "8.7",
        UpgradeCode = "{8D810B7A-AE22-443F-8698-54A9FFC96B59}",
        Kind = AppleDriverKind.ApplicationSupport64,
    };

    public static readonly AppleDriverPackage MobileDeviceSupport = new()
    {
        Key = "amds64",
        DisplayName = "Apple Mobile Device Support",
        FileName = "AppleMobileDeviceSupport64.msi",
        Url = "https://swcdn.apple.com/content/downloads/20/49/047-76422/qcw2a7028lr8yp4rdkrfyzkvlhi9q1gg2g/AppleMobileDeviceSupport64.msi",
        Sha256 = "B60533FB54E7BD81FFC52D99678A9CCE04E58CB54A76281BD7B1309F20D360E9",
        Version = "19.4.0.10",
        UpgradeCode = "{5CF0656E-F3B8-11DB-BA81-804E56D89593}",
        Kind = AppleDriverKind.MobileDeviceSupport,
    };

    /// <summary>按安装顺序排列：先框架，后设备支持（AMDS 依赖 AAS）。</summary>
    private static readonly List<AppleDriverPackage> _packages = new()
    {
        AppSupport32, AppSupport64, MobileDeviceSupport,
    };

    public static IReadOnlyList<AppleDriverPackage> All => _packages;

    public static AppleDriverPackage? For(AppleDriverKind kind)
    {
        foreach (var p in _packages)
            if (p.Kind == kind) return p;
        return null;
    }

    /// <summary>把本地覆盖文件里的 url/sha256/version 合并进来（有就用，没有就保留内置）。</summary>
    public static void ApplyLocalOverrides(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("packages", out var arr) ||
                arr.ValueKind != JsonValueKind.Array) return;

            foreach (var item in arr.EnumerateArray())
            {
                string key = item.TryGetProperty("key", out var k) ? (k.GetString() ?? "") : "";
                if (key.Length == 0) continue;

                for (int i = 0; i < _packages.Count; i++)
                {
                    if (!string.Equals(_packages[i].Key, key, StringComparison.OrdinalIgnoreCase)) continue;

                    var old = _packages[i];
                    _packages[i] = new AppleDriverPackage
                    {
                        Key = old.Key,
                        DisplayName = old.DisplayName,
                        FileName = old.FileName,
                        Kind = old.Kind,
                        UpgradeCode = old.UpgradeCode,
                        Url = Read(item, "url") ?? old.Url,
                        Sha256 = Read(item, "sha256") ?? old.Sha256,
                        Version = Read(item, "version") ?? old.Version,
                    };
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("读取驱动清单覆盖失败（忽略）: " + ex.Message);
        }

        static string? Read(JsonElement e, string name)
            => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
    }
}

public enum RepairItemState { Pending, Working, Done, Failed, Skipped }

public sealed class RepairProgress
{
    public string? ItemKey { get; init; }
    public RepairItemState? ItemState { get; init; }
    public string Message { get; init; } = "";
    public double Percent { get; init; }
}

public sealed class RepairResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public AppleDriverReport Report { get; init; } = new();
    public bool Reinstalled { get; init; }
    public bool Canceled { get; init; }
}

/// <summary>
/// 驱动修复的执行器。流程：
///   1) 按检测结果算出「要装哪些包」（已装的跳过）；
///   2) 从 Apple CDN 下载到 %LOCALAPPDATA%\iMag\Drivers（带 SHA256 校验，缓存复用）；
///   3) 生成一个 .cmd 脚本，把所有 msiexec 串起来，**只弹一次 UAC**；
///   4) 脚本把进度写进一个 progress 文件，这边轮询刷新界面；
///   5) 装完重新检测；若仍连不上设备，再走一遍「先卸载再安装」。
/// </summary>
public sealed class AppleDriverRepair
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        try { c.DefaultRequestHeaders.UserAgent.ParseAdd("iMag/" + BuildVersion.Version); }
        catch { /* 版本号里有非法字符就退回默认 UA，不影响下载 */ }
        return c;
    }

    public static string WorkDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag", "Drivers");

    private sealed class WorkItem
    {
        public AppleDriverPackage Package { get; init; } = null!;
        public bool UninstallFirst { get; init; }
        public string? ExistingProductCode { get; init; }
        public string LocalPath { get; set; } = "";
    }

    /// <summary>
    /// 执行修复。<paramref name="current"/> 为本次检测结果；
    /// <paramref name="allowReinstall"/> 为 true 时，装完仍连不上设备会自动卸载重装一遍。
    /// </summary>
    public async Task<RepairResult> RunAsync(
        AppleDriverReport current,
        bool allowReinstall,
        Func<bool>? isDeviceConnected,
        IProgress<RepairProgress>? progress,
        CancellationToken ct)
    {
        AppleDriverCatalog.ApplyLocalOverrides(Path.Combine(WorkDir, "catalog.json"));

        var report = current;
        bool reinstalled = false;

        // ---- 第一轮：补齐缺失 / 修复损坏 ----
        var plan = BuildPlan(report, uninstallFirst: false);
        bool didWork = plan.Count > 0 || ServiceNeedsStart(report);
        if (didWork)
        {
            var first = await RunPassAsync(plan, report, progress, ct);
            if (first.Canceled) return first;
            report = AppleDriverDetector.Detect();
        }
        else
        {
            progress?.Report(new RepairProgress { Message = L.T("AppleDriverInstall.Message.7d288fe6", "驱动状态正常，正在确认设备连接…"), Percent = 20 });
        }

        // ---- 第二轮：装完还是连不上 → 卸载重装 ----
        // 只在「这一轮确实动过东西」且「设备不是恢复模式/DFU」时才做：
        // 恢复模式下 usbmuxd 本来就不列设备，按「连不上」去重装驱动纯属白折腾。
        if (allowReinstall && didWork && !report.AppleUsbInRecovery && !ct.IsCancellationRequested)
        {
            bool connected = SafeConnected(isDeviceConnected);
            bool stillBroken = report.HasRequiredProblem;
            bool deviceButNoConnection = report.AppleUsbPresent && !connected;

            if (stillBroken || deviceButNoConnection)
            {
                progress?.Report(new RepairProgress
                {
                    Message = stillBroken
                        ? "仍有组件未就绪，正在卸载后重新安装…"
                        : "设备已插上但连接不上，正在卸载现有驱动后重装…",
                    Percent = 55,
                });

                var redo = BuildPlan(report, uninstallFirst: true);
                if (redo.Count > 0)
                {
                    var second = await RunPassAsync(redo, report, progress, ct);
                    if (second.Canceled) return second;
                    reinstalled = true;
                    report = AppleDriverDetector.Detect();
                    progress?.Report(new RepairProgress { Percent = 92, Message = L.T("AppleDriverInstall.Message.c63cd1c6", "重装完成，正在重新检测设备…") });
                }
            }
        }

        bool ok = !report.HasRequiredProblem;
        string msg = ok
            ? (report.AppleUsbPresent
                ? "驱动已就绪。请重新插拔数据线，并在设备上点\"信任\"。"
                : "驱动已就绪，等待设备接入。")
            : $"仍有组件未就绪：{report.BrokenSummary}";

        return new RepairResult { Ok = ok, Message = msg, Report = report, Reinstalled = reinstalled };
    }

    private static bool SafeConnected(Func<bool>? probe)
    {
        try { return probe?.Invoke() ?? false; }
        catch { return false; }
    }

    private static bool ServiceNeedsStart(AppleDriverReport report)
    {
        foreach (var i in report.Items)
            if (i.Kind == AppleDriverKind.MobileDeviceService && i.State == AppleDriverState.Broken)
                return true;
        return false;
    }

    private static List<WorkItem> BuildPlan(AppleDriverReport report, bool uninstallFirst)
    {
        var plan = new List<WorkItem>();

        foreach (var item in report.Items)
        {
            var pkg = AppleDriverCatalog.For(item.Kind);
            if (pkg == null) continue;                      // 服务项没有独立 MSI，跟着 AMDS 走

            if (item.State == AppleDriverState.Ok && !uninstallFirst) continue;   // 装好了就跳过

            string? productCode = FindProductCode(item.Kind);
            bool uninstall = uninstallFirst && !string.IsNullOrEmpty(productCode);

            plan.Add(new WorkItem
            {
                Package = pkg,
                UninstallFirst = uninstall,
                ExistingProductCode = productCode,
            });
        }

        return plan;
    }

    /// <summary>从「程序和功能」索引里取卸载用的 ProductCode（没登记就返回 null）。</summary>
    private static string? FindProductCode(AppleDriverKind kind)
    {
        var index = RegistryIndex.Read();
        var entry = kind switch
        {
            AppleDriverKind.ApplicationSupport32 => index.FindAppSupport(x64: false),
            AppleDriverKind.ApplicationSupport64 => index.FindAppSupport(x64: true),
            AppleDriverKind.MobileDeviceSupport => index.FindMobileDeviceSupport(),
            _ => null,
        };
        return entry?.ProductCode;
    }

    private async Task<RepairResult> RunPassAsync(
        List<WorkItem> plan, AppleDriverReport report,
        IProgress<RepairProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(WorkDir);

        // ---- 下载 ----
        for (int i = 0; i < plan.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = plan[i];
            progress?.Report(new RepairProgress
            {
                ItemKey = item.Package.Key,
                ItemState = RepairItemState.Working,
                Message = $"正在下载 {item.Package.DisplayName}…",
                Percent = plan.Count == 0 ? 10 : 10.0 + 50.0 * i / plan.Count,
            });

            string path = Path.Combine(WorkDir, item.Package.FileName);
            try
            {
                await EnsurePackageAsync(item.Package, path, p =>
                {
                    double slice = 50.0 / Math.Max(plan.Count, 1);
                    progress?.Report(new RepairProgress
                    {
                        ItemKey = item.Package.Key,
                        Message = $"正在下载 {item.Package.DisplayName}（{p:P0}）…",
                        Percent = 10 + 50.0 * i / Math.Max(plan.Count, 1) + slice * p,
                    });
                }, ct);
                item.LocalPath = path;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                App.Log($"下载 {item.Package.FileName} 失败: {ex.Message}");
                progress?.Report(new RepairProgress
                {
                    ItemKey = item.Package.Key,
                    ItemState = RepairItemState.Failed,
                    Message = $"下载失败：{ex.Message}",
                    Percent = 10 + 50.0 * (i + 1) / Math.Max(plan.Count, 1),
                });
                return new RepairResult
                {
                    Ok = false,
                    Message = $"下载 {item.Package.DisplayName} 失败：{ex.Message}",
                    Report = report,
                };
            }
        }

        // ---- 生成脚本 ----
        // 脚本里只用「相对本目录的文件名」，绝不写绝对路径：
        // .cmd 必须是纯 ASCII（cmd 按 OEM 代码页读批处理），而用户目录可能带中文，
        // 一旦把 C://Users//张三//... 写进脚本就会被写成问号。cd /d "%~dp0" 在运行时解析，
        // 中文路径由 cmd 自己按 Unicode 处理，不会经过文本编码。
        var steps = new List<ScriptStep>();
        foreach (var item in plan)
        {
            if (item.UninstallFirst && !string.IsNullOrEmpty(item.ExistingProductCode))
            {
                steps.Add(new ScriptStep(item.Package.Key, item.Package.DisplayName,
                    $"msiexec.exe /x \"{item.ExistingProductCode}\" /qn /norestart /l*v \"msi-{steps.Count}.log\"",
                    "正在卸载旧版本", IsUninstall: true));
            }
            steps.Add(new ScriptStep(item.Package.Key, item.Package.DisplayName,
                $"msiexec.exe /i \"{item.Package.FileName}\" /qn /norestart /l*v \"msi-{steps.Count}.log\"",
                "正在安装"));
        }
        steps.Add(new ScriptStep(null, "Apple Mobile Device 服务",
            "net start \"Apple Mobile Device Service\" >nul 2>&1", "正在启动服务",
            IsServiceStart: true));

        string stamp = DateTime.Now.ToString("HHmmss");
        string scriptPath = Path.Combine(WorkDir, $"repair-{stamp}.cmd");
        string progressPath = Path.Combine(WorkDir, "repair.progress");
        try { File.Delete(progressPath); } catch { }

        WriteScript(scriptPath, steps);

        progress?.Report(new RepairProgress { Percent = 62, Message = L.T("AppleDriverInstall.Message.940accf2", "正在请求管理员权限…") });

        // ---- 提权执行 ----
        var run = await RunElevatedAsync(scriptPath, progressPath, steps, progress, ct);
        if (run.Canceled)
            return new RepairResult { Ok = false, Canceled = true, Message = run.Message, Report = report };

        if (!run.Ok)
            return new RepairResult { Ok = false, Message = run.Message, Report = report };

        progress?.Report(new RepairProgress { Percent = 88, Message = L.T("AppleDriverInstall.Message.a1ea2c56", "安装完成，正在校验…") });

        var after = AppleDriverDetector.Detect();
        bool ok = !after.HasRequiredProblem;

        return new RepairResult
        {
            Ok = ok,
            Message = ok ? "驱动已安装完成。" : $"安装完成但仍未就绪：{after.BrokenSummary}",
            Report = after,
        };
    }

    private sealed record ScriptStep(
        string? ItemKey, string Label, string Command, string Caption,
        bool IsUninstall = false, bool IsServiceStart = false);

    /// <summary>
    /// 只写 ASCII：cmd 的默认代码页是 GBK，写中文进脚本会乱码甚至截断命令。
    /// 中文提示由 C# 侧根据 STEP 编号映射。
    /// </summary>
    private static void WriteScript(string scriptPath, List<ScriptStep> steps)
    {
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal");
        sb.AppendLine("cd /d \"%~dp0\"");          // 运行时解析中文路径，脚本文本保持纯 ASCII
        sb.AppendLine(">>\"repair.progress\" echo START");

        for (int i = 0; i < steps.Count; i++)
        {
            sb.AppendLine($">>\"repair.progress\" echo STEP {i}");
            sb.AppendLine(steps[i].Command);
            sb.AppendLine($">>\"repair.progress\" echo RC {i} %ERRORLEVEL%");
        }

        sb.AppendLine(">>\"repair.progress\" echo END");
        sb.AppendLine("exit /b 0");

        File.WriteAllText(scriptPath, sb.ToString(), Encoding.ASCII);
    }

    private sealed class RunOutcome
    {
        public bool Ok { get; init; }
        public bool Canceled { get; init; }
        public string Message { get; init; } = "";
    }

    private async Task<RunOutcome> RunElevatedAsync(
        string scriptPath, string progressPath, List<ScriptStep> steps,
        IProgress<RepairProgress>? progress, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = $"/c \"\"{scriptPath}\"\"",
            UseShellExecute = true,
            Verb = "runas",              // UAC：一次提权跑完整串，不要每个包弹一次
            WindowStyle = ProcessWindowStyle.Minimized,
            WorkingDirectory = WorkDir,
        };

        Process proc;
        try
        {
            var started = await Task.Run(() => Process.Start(psi));
            if (started == null)
                return new RunOutcome { Message = L.T("AppleDriverInstall.Message.795c794c", "无法启动安装进程。") };
            proc = started;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new RunOutcome { Canceled = true, Message = L.T("AppleDriverInstall.Message.8c6cfbe0", "已取消：没有同意管理员权限请求。") };
        }
        catch (Exception ex)
        {
            App.Log("启动驱动安装失败: " + ex.Message);
            return new RunOutcome { Message = "无法启动安装进程：" + ex.Message };
        }

        int nextStep = -1;
        var failed = new List<string>();

        using (proc)
        {
            var deadline = DateTime.UtcNow.AddMinutes(25);
            while (!proc.HasExited)
            {
                ReadProgress(progressPath, steps, ref nextStep, failed, progress);
                if (DateTime.UtcNow > deadline)
                {
                    return new RunOutcome { Message = L.T("AppleDriverInstall.Message.f1827973", "安装超时（超过 25 分钟），请重新插拔设备后再试。") };
                }
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(400, ct); }
                catch (OperationCanceledException) { break; }
            }

            ReadProgress(progressPath, steps, ref nextStep, failed, progress);
            int exitCode;
            try { exitCode = proc.ExitCode; }
            catch { exitCode = -1; }

            if (failed.Count > 0)
                return new RunOutcome
                {
                    Message = "安装未完全成功：" + string.Join("；", failed),
                };

            if (exitCode != 0 && exitCode != 3010)
            {
                // 3010 = 成功但需要重启
                return new RunOutcome { Message = $"安装脚本返回 {exitCode}（详见 {WorkDir} 下的 msi-*.log）" };
            }
        }

        return new RunOutcome { Ok = true, Message = "ok" };
    }

    private static void ReadProgress(string path, List<ScriptStep> steps,
        ref int nextStep, List<string> failed, IProgress<RepairProgress>? progress)
    {
        string[] lines;
        try
        {
            if (!File.Exists(path)) return;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.ASCII);
            lines = sr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch { return; }

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("STEP ", StringComparison.Ordinal))
            {
                if (!int.TryParse(line.AsSpan(5), out int idx)) continue;
                if (idx < 0 || idx >= steps.Count) continue;
                nextStep = idx;
                var step = steps[idx];
                progress?.Report(new RepairProgress
                {
                    ItemKey = step.ItemKey,
                    ItemState = RepairItemState.Working,
                    Message = $"{step.Caption}：{step.Label}…",
                    Percent = 62 + 26.0 * idx / Math.Max(steps.Count, 1),
                });
            }
            else if (line.StartsWith("RC ", StringComparison.Ordinal))
            {
                // RC <step> <code>
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) continue;
                if (!int.TryParse(parts[1], out int idx)) continue;
                if (!int.TryParse(parts[2], out int code)) continue;
                if (idx < 0 || idx >= steps.Count) continue;

                var step = steps[idx];
                // 1605 = 这个 ProductCode 其实没装（注册残留），卸载步当成功处理；
                // net start 对「服务已在运行」返回 2，同样算成功
                bool ok = code == 0 || code == 3010
                          || (step.IsUninstall && code == 1605)
                          || (step.IsServiceStart && code == 2);
                if (!ok)
                    failed.Add($"{step.Label}（{DescribeMsiCode(code)}）");

                progress?.Report(new RepairProgress
                {
                    ItemKey = step.ItemKey,
                    ItemState = ok ? RepairItemState.Done : RepairItemState.Failed,
                    Message = ok
                        ? $"{step.Label}：完成"
                        : $"{step.Label}：失败（{DescribeMsiCode(code)}）",
                    Percent = 62 + 26.0 * (idx + 1) / Math.Max(steps.Count, 1),
                });
            }
        }
    }

    /// <summary>把 msiexec 的返回码翻译成人话（1603 是最常见的「装不上」）。</summary>
    public static string DescribeMsiCode(int code) => code switch
    {
        0 => "成功",
        3010 => "成功（需要重启）",
        1602 => "用户取消",
        1603 => "安装失败（常见于旧版本卸载不干净 / 权限不足）",
        1618 => "另一个安装程序正在运行",
        1619 => "安装包无法打开",
        1620 => "安装包损坏",
        1622 => "打开日志文件失败",
        1625 => "被系统策略禁止",
        1633 => "平台不支持（32/64 位不匹配）",
        1638 => "已安装更新的版本",
        1605 => "该组件其实没装（注册表残留）",
        1641 => "已重启",
        _ => $"错误码 {code}",
    };

    private static async Task<bool> MatchesHashAsync(string path, string expected, CancellationToken ct)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[1 << 16];
            while (true)
            {
                int n = await fs.ReadAsync(buf.AsMemory(), ct);
                if (n <= 0) break;
                hash.AppendData(buf, 0, n);
            }
            return string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>下载到本地缓存；已存在且大小合理的直接复用。带 SHA256 校验。</summary>
    private static async Task EnsurePackageAsync(
        AppleDriverPackage pkg, string path, Action<double>? onProgress, CancellationToken ct)
    {
        if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024)
        {
            if (string.IsNullOrEmpty(pkg.Sha256) || await MatchesHashAsync(path, pkg.Sha256, ct))
            {
                onProgress?.Invoke(1.0);
                return;
            }
            try { File.Delete(path); } catch { }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var resp = await Http.GetAsync(pkg.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long total = resp.Content.Headers.ContentLength ?? 0;
        long received = 0;

        string tmp = path + ".part";
        string actual;
        using (var input = await resp.Content.ReadAsStreamAsync(ct))
        using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buf = new byte[1 << 16];
            while (true)
            {
                int n = await input.ReadAsync(buf.AsMemory(), ct);
                if (n <= 0) break;
                await output.WriteAsync(buf.AsMemory(0, n), ct);
                hash.AppendData(buf, 0, n);
                received += n;
                if (total > 0) onProgress?.Invoke((double)received / total);
            }

            actual = Convert.ToHexString(hash.GetHashAndReset());
        }

        // 校验在文件关闭之后做：Windows 上文件还开着时删/移都会失败。
        if (!string.IsNullOrEmpty(pkg.Sha256) &&
            !string.Equals(actual, pkg.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(tmp); } catch { }
            throw new InvalidOperationException("安装包校验失败（SHA256 不匹配），已放弃安装。");
        }

        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
        File.Move(tmp, path);
        onProgress?.Invoke(1.0);
    }
}
