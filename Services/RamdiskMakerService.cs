using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace iMag.Services;

/// <summary>
/// SSH ramdisk 引导文件组的制作管线。
///
/// 等价于 32bit-SSH-Ramdisk-Helper 的 Ramdisk_Maker.sh，用 C# 重写：
///   1. ipsw.me 取 BoardConfig（v4 device 接口，本地缓存 24 小时）
///   2. 从本地 IPSW（ZIP）直接读 BuildManifest.plist → 组件路径（不需要 partialzip）
///   3. 抽 6 个组件，按 IMG3 里有没有 KBAG 判断是否需要解密
///   4. 需要解密时向 FirmwareKeyService 要 IV/Key（iOS 10 的 32 位组件本身不加密）
///   5. ramdisk 扩盘注入 ssh 工具箱 → iBSS/iBEC 用内置补丁器处理 → 重新打包
///   6. 输出引导文件组：iBSS / iBEC / ramdisk.dmg / devicetree / kernelcache / applelogo
///
/// 工具链（GPL，随包分发，进程级调用不链接）：
///   xpwntool / hfsplus（32bit-SSH-Ramdisk-Helper bin/windows）；iBSS/iBEC 补丁由 IbootPatch 内置实现
/// 另需 MSYS2 运行库 msys-2.0.dll / msys-z.dll / msys-crypto-1.1.dll（随包）。
/// 许可与来源见关于页说明。
/// </summary>
public static class RamdiskMakerService
{
    /// <summary>制作进度（0-100）与当前步骤文案（调用方显示）。</summary>
    public sealed class Progress
    {
        public int Percent { get; init; }
        public string Step { get; init; } = "";
    }

    /// <summary>制作结果：输出目录里各文件的绝对路径。</summary>
    public sealed class Result
    {
        public string OutDir { get; init; } = "";
        public bool NeedKeys { get; init; }
        public bool LogoReplaced { get; init; }

        /// <summary>iBSS/iBEC 来源：pwned = 随包预置，ipsw = 从固件提取后自打补丁。</summary>
        public string BootSource { get; init; } = "";

        /// <summary>pwned iBEC 的 boot-args 是否改写成功（false 说明沿用出厂默认）。</summary>
        public bool BootArgsPatched { get; init; }
    }

    /// <summary>单个工具的调用封装。</summary>
    private sealed class ToolRun
    {
        public required string Name { get; init; }
        public required string Exe { get; init; }
        public required List<string> Args { get; init; }
        public string? WorkDir { get; init; }
    }

    private const string BootArgs = "rd=md0 -v amfi=0xff cs_enforcement_disable=1";

    // ------------------------------------------------------------------ 工具位置

    /// <summary>
    /// 可执行文件目录（xpwntool / hfsplus / irecovery …）。
    /// 优先打包路径 Tools\ramdisk\bin，开发期回退 .workbuddy\tmp\ramdisk\bin。
    /// </summary>
    public static string ToolsDir
    {
        get
        {
            if (_toolsDir == null)
            {
                // 自测/调试：显式指定含 exe 的目录
                var env = Environment.GetEnvironmentVariable("IMAG_RAMDISK_TOOLS");
                if (!string.IsNullOrWhiteSpace(env) && File.Exists(Path.Combine(env, "xpwntool.exe")))
                {
                    _toolsDir = env;
                }
                else
                {
                    var packaged = Path.Combine(AppContext.BaseDirectory, "Tools", "ramdisk", "bin");
                    if (File.Exists(Path.Combine(packaged, "xpwntool.exe")))
                    {
                        _toolsDir = packaged;
                    }
                    else
                    {
                        // 开发期：从输出目录逐级上溯，先找仓库里的 Tools\ramdisk\bin，
                        // 再找老的 .workbuddy\tmp\ramdisk\bin
                        var dir = new DirectoryInfo(AppContext.BaseDirectory);
                        string? found = null;
                        for (int i = 0; i < 9 && dir != null; i++, dir = dir.Parent)
                        {
                            var repo = Path.Combine(dir.FullName, "Tools", "ramdisk", "bin");
                            if (File.Exists(Path.Combine(repo, "xpwntool.exe"))) { found = repo; break; }
                            var tmp = Path.Combine(dir.FullName, ".workbuddy", "tmp", "ramdisk", "bin");
                            if (File.Exists(Path.Combine(tmp, "xpwntool.exe"))) { found = tmp; break; }
                        }
                        _toolsDir = found ?? packaged;
                    }
                }
            }
            return _toolsDir;
        }
    }
    private static string? _toolsDir;

    private static string SshTarPath
    {
        get
        {
            foreach (var p in new[]
                     {
                         Path.Combine(ToolsDir, "ssh.tar"),
                         Path.Combine(ToolsDir, "..", "ssh.tar"),
                         Path.Combine(ToolsDir, "..", "resources", "ssh.tar"),
                         Path.Combine(AppContext.BaseDirectory, "Tools", "ramdisk", "ssh.tar"),
                     })
            {
                var full = Path.GetFullPath(p);
                if (File.Exists(full)) return full;
            }
            return Path.Combine(AppContext.BaseDirectory, "Tools", "ramdisk", "ssh.tar");
        }
    }

    private static string Tool(string name) => Path.Combine(ToolsDir, name + ".exe");

    /// <summary>工具链是否齐全（缺一个就报名字，UI 用来给出明确提示）。</summary>
    public static string? CheckTools()
    {
        foreach (var t in new[] { "xpwntool", "hfsplus", "irecovery" })
            if (!File.Exists(Tool(t))) return t + ".exe";
        if (!File.Exists(SshTarPath)) return "ssh.tar";
        return null;
    }

    // ------------------------------------------------------------------ 主流程

    /// <summary>生成一台设备的 ramdisk 引导文件组。</summary>
    /// <param name="identifier">机型标识，如 iPhone5,2。</param>
    /// <param name="ipswPath">本地 IPSW 完整路径（先用固件下载工具下好）。</param>
    /// <param name="version">iOS 版本（如 10.3.3），密钥索引用。</param>
    /// <param name="buildId">构建号（如 14G60）。</param>
    /// <param name="outDir">输出目录。</param>
    /// <param name="onProgress">进度回调（后台线程）。</param>
    /// <param name="customLogo">可选：替换开机 logo 的 PNG 路径（留空保持原图）。</param>
    /// <param name="preferPwned">优先用随包 pwned iBSS/iBEC（省掉密钥与补丁，但 iBoot 版本被钉死）。</param>
    public static async Task<Result> BuildAsync(
        string identifier, string ipswPath, string version, string buildId,
        string outDir, IProgress<Progress>? onProgress, CancellationToken ct,
        string? customLogo = null, bool preferPwned = true)
    {
        void Step(int pct, string text)
        {
            onProgress?.Report(new Progress { Percent = pct, Step = text });
            DiagTracer.Trace("Ramdisk", $"[{pct}%] {text}");
        }

        if (!File.Exists(ipswPath)) throw new FileNotFoundException("找不到 IPSW 文件", ipswPath);
        // 工具是按 WorkingDirectory=work 启动的，相对路径会把参数解析错，这里统一成绝对路径
        ipswPath = Path.GetFullPath(ipswPath);
        outDir = Path.GetFullPath(outDir);
        var missing = CheckTools();
        if (missing != null) throw new FileNotFoundException($"缺少工具 {missing}（{ToolsDir}）");

        Directory.CreateDirectory(outDir);
        var work = Path.Combine(outDir, "work");
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);

        // 1) BoardConfig
        Step(2, "读取板卡配置");
        string? board = await GetBoardConfigAsync(identifier, ct).ConfigureAwait(false);

        // 1.5) 随包 pwned 引导文件：有且是明文就直接用，省掉 iBSS/iBEC 的密钥与补丁。
        //      不改变输出结构，引导阶段仍是「发 iBSS → 发 iBEC → …」，可随时换回固件路径。
        PwnedBoot.Set? pwned = null;
        if (preferPwned)
        {
            pwned = PwnedBoot.Resolve(identifier, out var why);
            if (pwned == null)
                DiagTracer.Trace("Ramdisk", "不用随包 pwned 引导文件：" + why);
            else
                DiagTracer.Trace("Ramdisk", "使用随包 pwned 引导文件：" + pwned.IbssPath);
        }

        // 2) 从 IPSW 里抽 BuildManifest
        Step(5, "读取 BuildManifest");
        var manifestPath = Path.Combine(work, "BuildManifest.plist");
        using (var zip = ZipFile.OpenRead(ipswPath))
        {
            var entry = zip.GetEntry("BuildManifest.plist")
                ?? throw new InvalidOperationException("IPSW 里没有 BuildManifest.plist");
            entry.ExtractToFile(manifestPath, overwrite: true);
        }
        var components = ParseBuildManifest(manifestPath, board);

        var order = new List<string> { "iBSS", "iBEC", "applelogo", "DeviceTree", "kernelcache", "RestoreRamDisk" };
        if (pwned != null) { order.Remove("iBSS"); order.Remove("iBEC"); }

        var lost = order.Where(n => !components.ContainsKey(n)).ToList();
        if (lost.Count > 0)
            throw new InvalidOperationException(
                $"BuildManifest 里缺组件（{string.Join("/", lost)}），板型 {board ?? "未知"}");

        // 3) 抽组件 + 判断是否需要密钥
        var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool needKeys = false;
        Step(10, "提取固件组件");
        using (var zip = ZipFile.OpenRead(ipswPath))
        {
            for (int i = 0; i < order.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var name = order[i];
                var inZip = components[name];
                var dst = Path.Combine(work, name);
                var entry = zip.GetEntry(inZip)
                    ?? throw new InvalidOperationException($"IPSW 里找不到 {inZip}");
                entry.ExtractToFile(dst, overwrite: true);
                extracted[name] = dst;
                if (HasKbag(dst)) needKeys = true;
            }
        }
        DiagTracer.Trace("Ramdisk", $"组件已提取，需要密钥={needKeys}");

        // 4) 需要时才取密钥（iOS 10 的 32 位组件不加密，wiki 也没有页面）
        var keys = new Dictionary<string, FirmwareKeyService.ComponentKeys>(StringComparer.OrdinalIgnoreCase);
        if (needKeys)
        {
            Step(20, "获取组件解密密钥");
            var got = await FirmwareKeyService.GetAsync(identifier, buildId, version, ct).ConfigureAwait(false);
            if (got == null || got.Count == 0)
                throw new InvalidOperationException("该固件的组件已加密，但密钥源不可用，请稍后重试");
            keys = got;
        }

        // 5) 解密（有 KBAG 的组件逐个解）
        var ready = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int idx = 0;
        foreach (var name in order)
        {
            ct.ThrowIfCancellationRequested();
            var src = extracted[name];
            if (HasKbag(src))
            {
                if (!keys.TryGetValue(name, out var k) || k.Iv.Length != 32 || k.Key.Length != 64)
                    throw new InvalidOperationException($"缺少组件 {name} 的解密密钥");
                var dec = Path.Combine(work, name + ".dec.img3");
                Step(24 + idx * 4, "解密组件 " + name);
                await RunAsync(new ToolRun
                {
                    Name = "xpwntool",
                    Exe = Tool("xpwntool"),
                    Args = new List<string> { src, dec, "-iv", k.Iv, "-k", k.Key, "-decrypt" },
                    WorkDir = work,
                }, ct).ConfigureAwait(false);
                ready[name] = dec;
            }
            else
            {
                ready[name] = src;
            }
            idx++;
        }

        // 6) ramdisk：解 raw → 扩盘 → 注入 ssh 工具箱 → 用原容器打包
        ct.ThrowIfCancellationRequested();
        Step(50, "制作 ramdisk（注入 SSH 工具箱）");
        var ramDec = ready["RestoreRamDisk"];
        var ramRaw = Path.Combine(work, "RestoreRamDisk.raw.dmg");
        await RunAsync(new ToolRun
        {
            Name = "xpwntool",
            Exe = Tool("xpwntool"),
            Args = new List<string> { ramDec, ramRaw },
            WorkDir = work,
        }, ct).ConfigureAwait(false);
        await RunAsync(new ToolRun
        {
            Name = "hfsplus",
            Exe = Tool("hfsplus"),
            Args = new List<string> { ramRaw, "grow", "31457280" },
            WorkDir = work,
        }, ct).ConfigureAwait(false);
        await RunAsync(new ToolRun
        {
            Name = "hfsplus",
            Exe = Tool("hfsplus"),
            Args = new List<string> { ramRaw, "untar", SshTarPath },
            WorkDir = work,
        }, ct).ConfigureAwait(false);
        var ramFinal = Path.Combine(outDir, "ramdisk.dmg");
        await RunAsync(new ToolRun
        {
            Name = "xpwntool",
            Exe = Tool("xpwntool"),
            Args = new List<string> { ramRaw, ramFinal, "-t", ramDec },
            WorkDir = work,
        }, ct).ConfigureAwait(false);

        // 7) iBSS / iBEC
        string bootSource;
        bool bootArgsPatched = true;
        if (pwned != null)
        {
            Step(72, "写入 pwned 引导文件");
            var (becPatched, rsaPatched) = PwnedBoot.Emit(pwned, outDir, BootArgs, ct);
            bootSource = "pwned";
            bootArgsPatched = becPatched;
            DiagTracer.Trace("Ramdisk",
                $"pwned 引导文件已写入（boot-args 改写={becPatched}，iBSS 签名点={rsaPatched}）");
        }
        else
        {
            // 从固件提取：解包 → 补丁 → 打包回原容器
            Step(72, "补丁 iBSS");
            await PatchIbootAsync("iBSS", null, outDir, work, ready, ct).ConfigureAwait(false);
            Step(82, "补丁 iBEC");
            await PatchIbootAsync("iBEC", BootArgs, outDir, work, ready, ct).ConfigureAwait(false);
            bootSource = "ipsw";
        }

        // 8) 设备树 / 内核 / 开机图
        Step(91, "拷贝设备树与内核");
        File.Copy(ready["DeviceTree"], Path.Combine(outDir, "devicetree"), overwrite: true);
        await PatchKernelAmfiAsync(ready["kernelcache"], Path.Combine(outDir, "kernelcache"), work, ct).ConfigureAwait(false);

        bool logoReplaced = false;
        var logoOut = Path.Combine(outDir, "applelogo");
        if (!string.IsNullOrWhiteSpace(customLogo) && File.Exists(customLogo))
        {
            try
            {
                AppleLogo.Replace(ready["applelogo"], customLogo!, logoOut);
                logoReplaced = true;
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("Ramdisk", "自定义 logo 失败，用原图：" + ex.Message);
                File.Copy(ready["applelogo"], logoOut, overwrite: true);
            }
        }
        else
        {
            File.Copy(ready["applelogo"], logoOut, overwrite: true);
        }

        // 清理工作目录（输出只留引导文件）
        try { Directory.Delete(work, recursive: true); } catch (Exception ex) { DiagTracer.Trace("Ramdisk", "清理 work 失败: " + ex.Message); }
        Step(100, "完成");

        return new Result
        {
            OutDir = outDir,
            NeedKeys = needKeys,
            LogoReplaced = logoReplaced,
            BootSource = bootSource,
            BootArgsPatched = bootArgsPatched,
        };
    }

    private static async Task PatchIbootAsync(
        string name, string? bootArgs, string outDir, string work,
        Dictionary<string, string> ready, CancellationToken ct)
    {
        var dec = ready[name];
        var raw = Path.Combine(work, name + ".raw");
        await RunAsync(new ToolRun
        {
            Name = "xpwntool",
            Exe = Tool("xpwntool"),
            Args = new List<string> { dec, raw },
            WorkDir = work,
        }, ct).ConfigureAwait(false);

        var patched = Path.Combine(work, name + ".patched");
        var bytes = await File.ReadAllBytesAsync(raw, ct).ConfigureAwait(false);

        if (IbootPatch.IsMovwImage(bytes))
        {
            // iOS 5-7：随包的 iBoot32Patcher 在这条路径上 MOVW 搜索是坏的，用内置实现
            if (!IbootPatch.Apply(bytes, bootArgs))
                throw new InvalidOperationException($"{name} 补丁失败：找不到 RSA 校验点");
            await File.WriteAllBytesAsync(patched, bytes, ct).ConfigureAwait(false);
            DiagTracer.Trace("Ramdisk", $"{name} 内置补丁完成（{bytes.Length} 字节）");
        }
        else
        {
            await RunAsync(new ToolRun
            {
                Name = "iBoot32Patcher",
                Exe = Tool("iBoot32Patcher"),
                Args = bootArgs == null
                    ? new List<string> { raw, patched, "-r" }
                    : new List<string> { raw, patched, "-r", "-d", "-b", bootArgs },
                WorkDir = work,
            }, ct).ConfigureAwait(false);
        }

        await RunAsync(new ToolRun
        {
            Name = "xpwntool",
            Exe = Tool("xpwntool"),
            Args = new List<string> { patched, Path.Combine(outDir, name), "-t", dec },
            WorkDir = work,
        }, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ IMG3

    /// <summary>
    /// 文件里是否带 KBAG（IMG3 的加密信息块）。有就必须解密，没有就是明文可直接用。
    /// IMG3 标签头 12 字节：name(4, 反序) + totalLength(4, 小端) + dataLength(4) + data。
    /// </summary>
    private static bool HasKbag(string path)
    {
        using var fs = File.OpenRead(path);
        var hdr = new byte[20];
        if (fs.Read(hdr, 0, 20) < 20) return false;
        if (hdr[0] != '3' || hdr[1] != 'g' || hdr[2] != 'm' || hdr[3] != 'I') return false;

        long len = fs.Length;
        long pos = 20;
        var tag = new byte[12];
        while (pos + 12 <= len)
        {
            fs.Position = pos;
            if (fs.Read(tag, 0, 12) < 12) break;
            string name = new string(new[] { (char)tag[3], (char)tag[2], (char)tag[1], (char)tag[0] });
            uint total = BitConverter.ToUInt32(tag, 4);
            if (total < 12 || pos + total > len) break;
            if (name == "KBAG") return true;
            pos += total;
        }
        return false;
    }

    // ------------------------------------------------------------------ 数据获取

    /// <summary>ipsw.me v4 device 接口 → boardconfig（本地缓存 24 小时）。</summary>
    private static async Task<string?> GetBoardConfigAsync(string identifier, CancellationToken ct)
    {
        var cacheDir = Path.Combine(AppContext.BaseDirectory, "cache");
        var cache = Path.Combine(cacheDir, "device-" + identifier.Replace(',', '_') + ".json");
        try
        {
            Directory.CreateDirectory(cacheDir);
            if (!File.Exists(cache) ||
                (DateTime.Now - File.GetLastWriteTime(cache)).TotalHours > 24)
            {
                using var c = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                var json = await c.GetStringAsync(
                    "https://api.ipsw.me/v4/device/" + Uri.EscapeDataString(identifier), ct)
                    .ConfigureAwait(false);
                await File.WriteAllTextAsync(cache, json, ct).ConfigureAwait(false);
            }
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(cache, ct).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("boardconfig", out var b) && b.ValueKind == JsonValueKind.String)
                return b.GetString();
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Ramdisk", "boardconfig 拉取失败: " + ex.Message);
            if (File.Exists(cache))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(cache));
                    if (doc.RootElement.TryGetProperty("boardconfig", out var b)) return b.GetString();
                }
                catch { }
            }
        }
        return null;
    }

    /// <summary>
    /// BuildManifest.plist（XML）→ 组件名 → IPSW 内路径。
    /// 优先 Erase 恢复身份（CustomerRamDisk），DeviceClass 与 boardconfig 一致。
    /// </summary>
    private static Dictionary<string, string> ParseBuildManifest(string path, string? board)
    {
        var doc = XDocument.Load(path);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var rootDict = doc.Root!.Element("dict")
            ?? throw new InvalidOperationException("BuildManifest 结构异常");
        var entries = PlistPairs(rootDict);
        if (!entries.TryGetValue("BuildIdentities", out var arrayEl) || arrayEl.Name != "array")
            throw new InvalidOperationException("BuildManifest 结构异常（缺 BuildIdentities）");

        var candidates = new List<(XElement Dict, bool Match, bool Erase)>();
        foreach (var idDict in arrayEl.Elements("dict"))
        {
            var idPairs = PlistPairs(idDict);
            if (!idPairs.TryGetValue("Info", out var infoEl) || infoEl.Name != "dict") continue;
            var info = PlistPairs(infoEl);
            string deviceClass = info.GetValueOrDefault("DeviceClass")?.Value ?? "";
            string behavior = info.GetValueOrDefault("RestoreBehavior")?.Value ?? "";
            bool match = board != null && deviceClass.Equals(board, StringComparison.OrdinalIgnoreCase);
            candidates.Add((idDict, match, behavior.Equals("Erase", StringComparison.OrdinalIgnoreCase)));
        }

        // 板型未知时：取第一个 Erase 身份
        var chosen = candidates
            .Where(c => board == null || c.Match)
            .OrderByDescending(c => c.Erase)
            .FirstOrDefault();
        if (chosen.Dict == null && candidates.Count > 0)
            chosen = candidates.OrderByDescending(c => c.Erase).First();

        if (chosen.Dict != null)
        {
            var idPairs = PlistPairs(chosen.Dict);
            if (idPairs.TryGetValue("Manifest", out var manifestEl))
            {
                var manifest = PlistPairs(manifestEl);
                foreach (var want in new[] { "iBSS", "iBEC", "applelogo", "DeviceTree", "kernelcache", "RestoreRamDisk" })
                {
                    var kv = manifest.FirstOrDefault(m => m.Key.Equals(want, StringComparison.OrdinalIgnoreCase));
                    if (kv.Value == null || kv.Value.Name != "dict") continue;
                    var cpair = PlistPairs(kv.Value);
                    // 路径在 Manifest.<组件>.Info.Path 里
                    if (!cpair.TryGetValue("Info", out var infoEl) || infoEl.Name != "dict") continue;
                    var infoPairs = PlistPairs(infoEl);
                    if (infoPairs.TryGetValue("Path", out var p) && p.Value.Length > 0)
                        result[want] = p.Value;
                }
            }
        }

        return result;
    }

    /// <summary>plist dict 元素 → key/value 元素字典（value 是元素本身）。</summary>
    private static Dictionary<string, XElement> PlistPairs(XElement dict)
    {
        var result = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        XElement? key = null;
        foreach (var child in dict.Elements())
        {
            if (child.Name == "key") { key = child; }
            else if (key != null)
            {
                result[key.Value] = child;
                key = null;
            }
        }
        return result;
    }

    // ------------------------------------------------------------------ 进程

    private static async Task RunAsync(ToolRun run, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(run.Exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = run.WorkDir ?? "",
        };
        foreach (var a in run.Args) psi.ArgumentList.Add(a);

        DiagTracer.Trace("Ramdisk", $"run {run.Name}: {string.Join(" ", run.Args.Select(a => a.Length > 48 ? a[..48] + "…" : a))}");

        using var p = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 {run.Name}");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        try
        {
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(); } catch { }
            throw;
        }
        string err = (await stderr.ConfigureAwait(false)).Trim();
        string output = (await stdout.ConfigureAwait(false)).Trim();

        if (p.ExitCode != 0)
            throw new InvalidOperationException(
                $"{run.Name} 失败（退出码 {p.ExitCode}）：{Truncate(err.Length > 0 ? err : output, 300)}");
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    /// <summary>
    /// 内核 AMFI 补丁。A4 + iOS 6.1.6 实测结论：
    ///   6.1.6 的内核**不认** amfi_get_out_of_my_way / amfi=0xff / cs_enforcement_disable
    ///   （字符串在核心里，但逻辑不读），所以只改 iBEC 的 boot-args 在 6.1.6 上完全无效；
    ///   必须在核心里改掉那一处 4 字节，ramdisk 里未签名的程序（bash / restored 相关）才不会被杀。
    ///
    /// 做法：解压 → 按特征改字节 → 用原容器重封装。
    /// 找不到特征时**原样拷贝**（6.1.3 及更早的内核本来就认启动参数，不需要这个补丁）。
    /// </summary>
    private static async Task PatchKernelAmfiAsync(string decImg3, string outPath, string work, CancellationToken ct)
    {
        var raw = Path.Combine(work, "kernelcache.raw");

        try
        {
            await RunAsync(new ToolRun
            {
                Name = "xpwntool",
                Exe = Tool("xpwntool"),
                Args = new List<string> { decImg3, raw },
                WorkDir = work,
            }, ct).ConfigureAwait(false);

            var bytes = await File.ReadAllBytesAsync(raw, ct).ConfigureAwait(false);
            if (AmfiKernelPatch.TryApply(bytes, out var reason))
            {
                await File.WriteAllBytesAsync(raw, bytes, ct).ConfigureAwait(false);
                await RunAsync(new ToolRun
                {
                    Name = "xpwntool",
                    Exe = Tool("xpwntool"),
                    Args = new List<string> { raw, outPath, "-t", decImg3 },
                    WorkDir = work,
                }, ct).ConfigureAwait(false);

                DiagTracer.Trace("Ramdisk", AmfiKernelPatch.Describe(true));
                return;
            }

            DiagTracer.Trace("Ramdisk", "内核未打 AMFI 补丁：" + (reason ?? "未知原因"));
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Ramdisk", "AMFI 补丁失败，改用原内核: " + ex.Message);
        }

        File.Copy(decImg3, outPath, overwrite: true);
    }
}
