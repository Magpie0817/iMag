using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace iMag.Services;

/// <summary>dpkg 数据库里的一个包（越狱插件、命令行工具、依赖库都算）。</summary>
public sealed class InstalledPlugin
{
    public string Package { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string Section { get; set; } = "";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    public string Status { get; set; } = "";
    public long SizeKb { get; set; }

    /// <summary>dpkg 状态是 `install ok installed`。`deinstall ok config-files` 只是卸载后的残留配置。</summary>
    public bool Installed { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Package : Name;

    public string SizeText => SizeKb <= 0 ? "" : SizeKb >= 1024
        ? $"{SizeKb / 1024.0:0.#} MB"
        : $"{SizeKb} KB";

    public string StateText => Installed ? "已安装" : "残留配置";

    /// <summary>搜索用：名字 / 包名 / 描述里任意一处命中即可。</summary>
    public bool Matches(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        return DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || Package.Contains(query, StringComparison.OrdinalIgnoreCase)
            || Description.Contains(query, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>插件注入目录里的一个文件（.dylib / .plist）。</summary>
public sealed class TweakFileEntry
{
    public string Dir { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>带 .bak 后缀 = 之前被停用过（例如 bbver）。</summary>
    public bool Disabled { get; set; }

    public string Path => Dir.TrimEnd('/') + "/" + Name;
    public string StateText => Disabled ? "已停用" : "生效中";
}

/// <summary>一次插件清单读取的结论。</summary>
public sealed class PluginSnapshot
{
    /// <summary>SSH / AFC / SSH+AFC；空串表示两条通道都不通。</summary>
    public string Channel { get; set; } = "";

    /// <summary>rootless 越狱的根前缀（/var/jb），传统越狱为空串。</summary>
    public string RootPrefix { get; set; } = "";

    /// <summary>能读到根文件系统（不是被 chroot 的媒体域）。</summary>
    public bool Root { get; set; }

    public List<InstalledPlugin> Packages { get; set; } = new();
    public List<TweakFileEntry> TweakFiles { get; set; } = new();
    public string? Detail { get; set; }

    public bool Ok => Packages.Count > 0 || TweakFiles.Count > 0;
    public int InstalledCount => Packages.Count(p => p.Installed);
}

/// <summary>一条安装 / 卸载记录（来自 dpkg.log 或 apt history.log）。</summary>
public sealed class InstallRecord
{
    public DateTime? Time { get; set; }
    public string Action { get; set; } = "";
    public string Package { get; set; } = "";
    public string Version { get; set; } = "";
    public string Source { get; set; } = "";

    public string TimeText => Time?.ToString("yyyy-MM-dd HH:mm:ss") ?? "";
}

/// <summary>安装记录 + 设备上现存的 deb 缓存。</summary>
public sealed class PluginHistory
{
    public string Channel { get; set; } = "";
    public List<InstallRecord> Records { get; set; } = new();
    public List<string> CachedDebs { get; set; } = new();
    public string? Detail { get; set; }
    public bool Ok => Channel.Length > 0;
}

/// <summary>一次装 / 卸的结果。Log 是设备上命令的原始输出（给用户看安装失败原因）。</summary>
public sealed class PluginActionResult
{
    public bool Ok { get; init; }
    public string Log { get; init; } = "";
    public string Error { get; init; } = "";

    public static PluginActionResult Success(string log) => new() { Ok = true, Log = log };
    public static PluginActionResult Fail(string error, string log = "") => new() { Error = error, Log = log };
}

/// <summary>
/// 越狱插件管理：读 dpkg 数据库、装 / 卸 deb、读安装记录。
///
/// 所有越狱商店（Cydia / Sileo / Zebra / Installer）最终都用 dpkg + APT 落地，
/// 所以「包清单」就是 <c>dpkg/status</c>，「安装记录」就是 <c>dpkg.log</c> 与
/// <c>apt/history.log</c> —— 不需要逐个商店去猜它的私有数据库。
///
/// 读清单有两条通道：SSH（装了 OpenSSH 时最完整）与 AFC（能读到根域时可用）；
/// 装 / 卸只走 SSH，因为必须执行 dpkg —— 没装 OpenSSH 时界面会明确说明原因。
/// </summary>
public static class JailbreakPlugins
{
    /// <summary>默认的 deb 暂存目录：媒体区，没有根域也能用 AFC 写进去。</summary>
    public const string DefaultDebDir = "/var/mobile/Media/iMag/debs";

    private const int StatusMaxBytes = 4 * 1024 * 1024;

    private static readonly string[] StatusPaths =
    {
        "/var/lib/dpkg/status",
        "/private/var/lib/dpkg/status",
        "/var/jb/var/lib/dpkg/status",
        "/private/var/jb/var/lib/dpkg/status",
    };

    private static readonly string[] TweakDirs =
    {
        "/Library/MobileSubstrate/DynamicLibraries",
        "/Library/TweakInject",
        "/usr/lib/TweakInject",
        "/var/jb/Library/MobileSubstrate/DynamicLibraries",
        "/var/jb/Library/TweakInject",
        "/var/jb/usr/lib/TweakInject",
        "/var/containers/Bundle/tweaksupport/Library/MobileSubstrate/DynamicLibraries",
        "/var/containers/Bundle/tweaksupport/Library/TweakInject",
        "/var/containers/Bundle/tweaksupport/usr/lib/TweakInject",
    };

    private const string PathPrefix =
        "export PATH=/usr/bin:/bin:/usr/sbin:/sbin:/usr/local/bin:/var/jb/usr/bin:/var/jb/bin:$PATH; ";

    // ------------------------------------------------------------------ 读清单

    /// <summary>读取已安装插件与注入目录里的文件。SSH 不行就退到 AFC。</summary>
    public static PluginSnapshot Load(string udid)
    {
        var bySsh = LoadBySsh(udid, out string sshDetail);

        if (bySsh is { Ok: true })
        {
            // SSH 能读到 dpkg 数据库时，注入目录再补一遍 AFC（两边都不贵，合并去重）
            var byAfc = LoadByAfc(udid, out _);
            if (byAfc != null) Merge(bySsh, byAfc);
            return bySsh;
        }

        var afc = LoadByAfc(udid, out string afcDetail);
        if (afc is { Ok: true }) return afc;

        return new PluginSnapshot
        {
            Detail = $"SSH：{sshDetail}；AFC：{afcDetail}",
        };
    }

    /// <summary>只读一次（不跑 SSH），给需要快速判断的场景用。</summary>
    public static PluginSnapshot LoadByAfc(string udid, out string detail)
    {
        detail = "";
        var snapshot = new PluginSnapshot { Channel = "" };

        foreach (var path in StatusPaths)
        {
            if (!DeviceFileSystem.TryReadText(udid, path, StatusMaxBytes, true, out string text, out _))
                continue;

            ParseStatus(text, snapshot);
            if (path.Contains("/var/jb/", StringComparison.Ordinal)) snapshot.RootPrefix = "/var/jb";
            snapshot.Root = true;
            break;
        }

        foreach (var dir in TweakDirs)
        {
            var listing = DeviceFileSystem.List(udid, dir, true);
            if (!listing.Ok) continue;

            snapshot.Root = true;
            foreach (var entry in listing.Entries)
            {
                if (entry.IsDir) continue;
                snapshot.TweakFiles.Add(new TweakFileEntry
                {
                    Dir = dir,
                    Name = entry.Name,
                    Disabled = IsDisabledName(entry.Name),
                });
            }
        }

        if (snapshot.Packages.Count > 0 || snapshot.TweakFiles.Count > 0)
        {
            snapshot.Channel = "AFC";
            SortSnapshot(snapshot);
            DiagTracer.Trace("Plugins",
                $"AFC 清单：包 {snapshot.Packages.Count} 个（已安装 {snapshot.InstalledCount}），插件文件 {snapshot.TweakFiles.Count} 个");
        }
        else detail = "AFC 读不到 dpkg 数据库";

        return snapshot;
    }

    private static PluginSnapshot LoadBySsh(string udid, out string detail)
    {
        detail = "";
        var sb = new StringBuilder();
        sb.Append(PathPrefix);
        sb.Append("echo \"__OK__\"; ");

        // rootless（Dopamine / roothide）根目录
        sb.Append("if [ -d /var/jb/Library/MobileSubstrate ] || [ -d /var/jb/usr/lib/TweakInject ] || [ -d /var/jb/var/lib/dpkg ]; ")
          .Append("then echo \"R|/var/jb\"; else echo \"R|\"; fi; ");

        // dpkg 数据库：内容整段交给客户端解析，脚本不做词法处理
        sb.Append("for f in /var/lib/dpkg/status /var/jb/var/lib/dpkg/status; do ")
          .Append("[ -f \"$f\" ] || continue; ")
          .Append("echo \"__S__|$f\"; cat \"$f\"; echo \"__E__\"; done; ");

        sb.Append("for d in");
        foreach (var dir in TweakDirs) sb.Append(" \"").Append(dir).Append('"');
        sb.Append("; do [ -d \"$d\" ] || continue; echo \"__D__|$d\"; ls -1 \"$d\"; echo \"__E__\"; done; ");

        sb.Append("echo \"__DONE__\"");

        if (!DeviceSsh.TryRun(udid, sb.ToString(), TimeSpan.FromSeconds(30),
                out string stdout, out string stderr, out detail))
        {
            detail = "SSH 不可用（" + detail + "）";
            return new PluginSnapshot { Detail = detail };
        }

        var snapshot = ParseSnapshot(stdout, "SSH");
        if (!snapshot.Ok && !string.IsNullOrWhiteSpace(stderr))
            snapshot.Detail = stderr.Trim();
        return snapshot;
    }

    private static PluginSnapshot ParseSnapshot(string stdout, string channel)
    {
        var snapshot = new PluginSnapshot { Channel = channel };
        var status = new StringBuilder();
        string? statusPath = null;
        string? dir = null;
        bool inStatus = false;
        bool done = false;

        foreach (var raw in (stdout ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd('\r');

            if (line.StartsWith("__S__|", StringComparison.Ordinal))
            {
                statusPath = line.Substring(6).Trim();
                status.Clear();
                inStatus = true;
                dir = null;
                continue;
            }

            if (line.StartsWith("__D__|", StringComparison.Ordinal))
            {
                dir = line.Substring(6).Trim();
                inStatus = false;
                continue;
            }

            if (line.StartsWith("R|", StringComparison.Ordinal))
            {
                snapshot.RootPrefix = line.Substring(2).Trim();
                snapshot.Root = snapshot.RootPrefix.Length > 0;
                continue;
            }

            if (line == "__E__")
            {
                if (inStatus && statusPath != null)
                {
                    ParseStatus(status.ToString(), snapshot);
                    snapshot.Root = true;
                    if (statusPath.Contains("/var/jb/", StringComparison.Ordinal)) snapshot.RootPrefix = "/var/jb";
                }
                inStatus = false;
                dir = null;
                status.Clear();
                continue;
            }

            if (line == "__DONE__") { done = true; break; }

            if (inStatus) { status.AppendLine(line); continue; }

            if (dir != null)
            {
                string name = line.Trim();
                if (name.Length == 0 || name == "." || name == "..") continue;
                snapshot.TweakFiles.Add(new TweakFileEntry
                {
                    Dir = dir,
                    Name = name,
                    Disabled = IsDisabledName(name),
                });
            }
        }

        if (!done) snapshot.Detail = "脚本没有跑完（输出被截断）";
        SortSnapshot(snapshot);
        return snapshot;
    }

    private static void SortSnapshot(PluginSnapshot snapshot)
    {
        snapshot.Packages = snapshot.Packages
            .OrderByDescending(p => p.Installed)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        snapshot.TweakFiles = snapshot.TweakFiles
            .OrderBy(t => t.Dir, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void Merge(PluginSnapshot target, PluginSnapshot extra)
    {
        if (target.Channel.Length == 0) target.Channel = extra.Channel;
        else if (extra.Channel.Length > 0 && !target.Channel.Contains(extra.Channel, StringComparison.Ordinal))
            target.Channel += "+" + extra.Channel;

        target.Root |= extra.Root;
        if (target.RootPrefix.Length == 0) target.RootPrefix = extra.RootPrefix;

        if (target.Packages.Count == 0) target.Packages = extra.Packages;

        var seen = new HashSet<string>(target.TweakFiles.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var file in extra.TweakFiles)
            if (seen.Add(file.Path)) target.TweakFiles.Add(file);
    }

    /// <summary>dpkg status：空行分隔的 stanza，字段值可用空格续行。</summary>
    private static void ParseStatus(string text, PluginSnapshot snapshot)
    {
        var stanza = new StringBuilder();

        void Flush()
        {
            if (stanza.Length == 0) return;
            var fields = DebPackage.ParseFields(stanza.ToString());
            stanza.Clear();

            if (!fields.TryGetValue("Package", out string? package) || string.IsNullOrWhiteSpace(package)) return;

            string status = fields.TryGetValue("Status", out var st) ? st : "";
            long.TryParse(fields.TryGetValue("Installed-Size", out var size) ? size : "", out long sizeKb);

            snapshot.Packages.Add(new InstalledPlugin
            {
                Package = package.Trim(),
                Name = fields.TryGetValue("Name", out var name) ? name.Trim() : "",
                Version = fields.TryGetValue("Version", out var version) ? version.Trim() : "",
                Architecture = fields.TryGetValue("Architecture", out var arch) ? arch.Trim() : "",
                Section = fields.TryGetValue("Section", out var section) ? section.Trim() : "",
                Author = fields.TryGetValue("Author", out var author) ? author.Trim()
                       : fields.TryGetValue("Maintainer", out var maintainer) ? maintainer.Trim() : "",
                Description = fields.TryGetValue("Description", out var desc) ? desc.Trim() : "",
                Status = status,
                SizeKb = sizeKb,
                Installed = status.EndsWith("installed", StringComparison.OrdinalIgnoreCase),
            });
        }

        foreach (var raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Trim().Length == 0) { Flush(); continue; }
            stanza.AppendLine(raw);
        }
        Flush();
    }

    private static bool IsDisabledName(string name)
    {
        int dot = name.LastIndexOf(".bak", StringComparison.OrdinalIgnoreCase);
        if (dot < 0) return false;

        string tail = name.Substring(dot + 4);
        if (tail.Length == 0) return true;
        foreach (char c in tail) if (c < '0' || c > '9') return false;
        return true;
    }

    // ------------------------------------------------------------------ 装 / 卸

    /// <summary>卸载（purge=true 连配置文件一起删）。</summary>
    public static PluginActionResult Uninstall(string udid, IReadOnlyList<string> packages, bool purge)
    {
        var valid = packages.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).ToList();
        if (valid.Count == 0) return PluginActionResult.Fail("没有选择要卸载的插件");

        foreach (var p in valid)
            if (!IsSafePackageName(p))
                return PluginActionResult.Fail("包名不合法，已拒绝执行：" + p);

        string list = string.Join(" ", valid.Select(p => "'" + p + "'"));
        string script = PathPrefix +
            "__d=$(command -v dpkg 2>/dev/null); " +
            "[ -z \"$__d\" ] && [ -x /var/jb/usr/bin/dpkg ] && __d=/var/jb/usr/bin/dpkg; " +
            "if [ -z \"$__d\" ]; then echo 'NO_DPKG'; exit 0; fi; " +
            "for p in " + list + "; do echo \"##PKG $p\"; \"$__d\" " + (purge ? "-P" : "-r") + " \"$p\" 2>&1; echo \"##RC $?\"; done";

        if (!DeviceSsh.TryRun(udid, script, TimeSpan.FromSeconds(60),
                out string stdout, out string stderr, out string detail))
            return PluginActionResult.Fail("无法通过 SSH 连接设备（" + detail + "）");

        string log = Join(stdout, stderr);
        if (log.Contains("NO_DPKG", StringComparison.Ordinal))
            return PluginActionResult.Fail("设备上没有找到 dpkg，无法卸载", log);

        bool ok = ParseReturnCodes(log, out int failed);
        DiagTracer.Trace("Plugins", $"卸载 {string.Join("、", valid)}（purge={purge}）：{(ok ? "成功" : failed + " 个失败")}");
        return ok
            ? PluginActionResult.Success(log)
            : PluginActionResult.Fail($"{failed} 个插件卸载失败，请查看下方输出", log);
    }

    /// <summary>把本机 deb 上传到设备的暂存目录并安装。</summary>
    public static PluginActionResult Install(string udid, string localDeb, string remoteDir, out string remotePath)
    {
        remotePath = "";

        if (!localDeb.EndsWith(".deb", StringComparison.OrdinalIgnoreCase))
            return PluginActionResult.Fail("只支持 .deb 文件");
        if (!System.IO.File.Exists(localDeb))
            return PluginActionResult.Fail("文件不存在");

        string dir = NormalizeRemoteDir(remoteDir);
        var upload = DeviceFileSystem.Upload(udid, localDeb, dir, false);
        if (!upload.Ok) return PluginActionResult.Fail("上传 deb 失败：" + upload.Error);

        remotePath = upload.RemotePath;
        return InstallFromPath(udid, remotePath);
    }

    /// <summary>安装设备上已有的 deb（例如之前上传到暂存目录里的那些）。</summary>
    public static PluginActionResult InstallFromPath(string udid, string remotePath)
    {
        if (!IsSafeRemoteDeb(remotePath))
            return PluginActionResult.Fail("deb 路径不合法，已拒绝执行");

        string script = PathPrefix +
            "__d=$(command -v dpkg 2>/dev/null); " +
            "[ -z \"$__d\" ] && [ -x /var/jb/usr/bin/dpkg ] && __d=/var/jb/usr/bin/dpkg; " +
            "if [ -z \"$__d\" ]; then echo 'NO_DPKG'; exit 0; fi; " +
            "\"$__d\" -i '" + remotePath + "' 2>&1; echo \"##RC $?\"";

        // 大包解压 + 写盘要时间，给 3 分钟
        if (!DeviceSsh.TryRun(udid, script, TimeSpan.FromMinutes(3),
                out string stdout, out string stderr, out string detail))
            return PluginActionResult.Fail("无法通过 SSH 连接设备（" + detail + "）");

        string log = Join(stdout, stderr);
        if (log.Contains("NO_DPKG", StringComparison.Ordinal))
            return PluginActionResult.Fail("设备上没有找到 dpkg，无法安装", log);

        bool ok = ParseReturnCodes(log, out _);
        DiagTracer.Trace("Plugins", $"安装 {remotePath}：{(ok ? "成功" : "失败")}");
        return ok
            ? PluginActionResult.Success(log)
            : PluginActionResult.Fail("安装失败，请查看下方输出", log);
    }

    /// <summary>列暂存目录里已有的 deb。</summary>
    public static List<DeviceFileEntry> ListDebs(string udid, string remoteDir, out string error)
    {
        string dir = NormalizeRemoteDir(remoteDir);
        var listing = DeviceFileSystem.List(udid, dir, false);
        if (!listing.Ok)
        {
            error = listing.Error;
            return new List<DeviceFileEntry>();
        }

        error = "";
        return listing.Entries
            .Where(e => !e.IsDir && e.Name.EndsWith(".deb", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>让桌面重新加载（respring）。卸载 / 安装后才需要，界面会单独提供按钮。</summary>
    public static PluginActionResult Respring(string udid)
    {
        string script = PathPrefix + "killall -9 SpringBoard 2>/dev/null || sbreload 2>/dev/null; echo done";
        if (!DeviceSsh.TryRun(udid, script, TimeSpan.FromSeconds(30),
                out string stdout, out string stderr, out string detail))
            return PluginActionResult.Fail("无法通过 SSH 连接设备（" + detail + "）");

        return PluginActionResult.Success(Join(stdout, stderr));
    }

    // ------------------------------------------------------------------ 安装记录

    /// <summary>读 dpkg.log / apt history.log（各取末尾 800 行）与 deb 缓存清单。</summary>
    public static PluginHistory LoadHistory(string udid)
    {
        var sb = new StringBuilder();
        sb.Append(PathPrefix);

        sb.Append("for f in /var/log/dpkg.log /var/log/dpkg.log.1 ")
          .Append("/var/log/apt/history.log /var/log/apt/history.log.1 ")
          .Append("/var/jb/var/log/dpkg.log /var/jb/var/log/apt/history.log; do ")
          .Append("[ -f \"$f\" ] || continue; echo \"__L__|$f\"; tail -n 800 \"$f\" 2>/dev/null; echo \"__E__\"; done; ");

        sb.Append("for f in /var/cache/apt/archives/*.deb /var/jb/var/cache/apt/archives/*.deb; do ")
          .Append("[ -f \"$f\" ] && echo \"__C__|$f\"; done; ");

        sb.Append("echo \"__DONE__\"");

        if (!DeviceSsh.TryRun(udid, sb.ToString(), TimeSpan.FromSeconds(40),
                out string stdout, out string stderr, out string detail))
        {
            return new PluginHistory { Detail = "无法通过 SSH 连接设备（" + detail + "）" };
        }

        var history = new PluginHistory { Channel = "SSH" };
        var buffer = new StringBuilder();
        string? file = null;
        bool inSection = false;

        foreach (var raw in (stdout ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd('\r');

            if (line.StartsWith("__L__|", StringComparison.Ordinal))
            {
                file = line.Substring(6).Trim();
                buffer.Clear();
                inSection = true;
                continue;
            }

            if (line.StartsWith("__C__|", StringComparison.Ordinal))
            {
                string path = line.Substring(6).Trim();
                if (path.Length > 0) history.CachedDebs.Add(path);
                continue;
            }

            if (line == "__E__")
            {
                if (inSection && file != null) ParseLog(file, buffer.ToString(), history);
                inSection = false;
                buffer.Clear();
                continue;
            }

            if (line == "__DONE__") break;
            if (inSection) buffer.AppendLine(line);
        }

        history.Records = history.Records
            .OrderByDescending(r => r.Time ?? DateTime.MinValue)
            .Take(500)
            .ToList();

        if (!string.IsNullOrWhiteSpace(stderr)) history.Detail = stderr.Trim();
        DiagTracer.Trace("Plugins",
            $"安装记录：{history.Records.Count} 条，缓存 deb {history.CachedDebs.Count} 个");
        return history;
    }

    private static void ParseLog(string path, string text, PluginHistory history)
    {
        bool apt = path.Contains("apt", StringComparison.OrdinalIgnoreCase);
        string source = apt ? "APT" : "dpkg";

        if (!apt)
        {
            foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4) continue;
                if (parts[0].Length != 10 || parts[1].Length < 8) continue;

                string action = parts[2];
                if (action != "install" && action != "upgrade" && action != "remove" && action != "purge") continue;

                string pkg = parts[3];
                int colon = pkg.IndexOf(':');
                string arch = colon > 0 ? pkg.Substring(colon + 1) : "";
                if (colon > 0) pkg = pkg.Substring(0, colon);

                // install/upgrade: 旧版本 新版本；remove/purge: 已装版本 <none>
                string version = "";
                if (action is "install" or "upgrade")
                {
                    if (parts.Length >= 6) version = Clean(parts[5]);
                    else if (parts.Length >= 5) version = Clean(parts[4]);
                }
                else if (parts.Length >= 5) version = Clean(parts[4]);

                if (arch.Length > 0 && version.EndsWith(":" + arch, StringComparison.Ordinal))
                    version = version.Substring(0, version.Length - arch.Length - 1);

                history.Records.Add(new InstallRecord
                {
                    Time = ParseDateTime(parts[0] + " " + parts[1]),
                    Action = action switch
                    {
                        "install" => "安装",
                        "upgrade" => "升级",
                        "remove" => "卸载",
                        _ => "清除",
                    },
                    Package = pkg,
                    Version = version,
                    Source = source,
                });
            }
            return;
        }

        // apt history.log：Start-Date + Install/Upgrade/Remove 一行多个「包 (版本)」
        DateTime? start = null;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("Start-Date:", StringComparison.Ordinal))
            {
                start = ParseDateTime(line.Substring(11).Trim());
                continue;
            }

            string action = line.StartsWith("Install:", StringComparison.Ordinal) ? "安装"
                          : line.StartsWith("Upgrade:", StringComparison.Ordinal) ? "升级"
                          : line.StartsWith("Remove:", StringComparison.Ordinal) ? "卸载"
                          : line.StartsWith("Purge:", StringComparison.Ordinal) ? "清除"
                          : "";
            if (action.Length == 0) continue;

            int colon = line.IndexOf(':');
            string body = colon >= 0 ? line.Substring(colon + 1) : "";

            foreach (var item in body.Split(','))
            {
                string entry = item.Trim();
                if (entry.Length == 0) continue;

                string version = "";
                int open = entry.IndexOf('(');
                if (open > 0)
                {
                    int close = entry.IndexOf(')', open);
                    version = close > open ? entry.Substring(open + 1, close - open - 1).Trim() : "";
                    entry = entry.Substring(0, open).Trim();
                }

                int archColon = entry.IndexOf(':');
                if (archColon > 0) entry = entry.Substring(0, archColon);

                if (entry.Length == 0) continue;
                history.Records.Add(new InstallRecord
                {
                    Time = start,
                    Action = action,
                    Package = entry,
                    Version = version,
                    Source = source,
                });
            }
        }
    }

    private static string Clean(string text)
        => text is "<none>" or "(none)" ? "" : text;

    private static DateTime? ParseDateTime(string text)
        => DateTime.TryParse(text.Replace("  ", " "), out var value) ? value : null;

    /// <summary>清空安装记录（只清主日志，旋转出来的旧文件保留）。</summary>
    public static PluginActionResult ClearHistory(string udid)
    {
        string script = PathPrefix +
            "for f in /var/log/dpkg.log /var/log/apt/history.log /var/jb/var/log/dpkg.log /var/jb/var/log/apt/history.log; do " +
            "[ -f \"$f\" ] && : > \"$f\"; done; echo done";

        if (!DeviceSsh.TryRun(udid, script, TimeSpan.FromSeconds(30),
                out string stdout, out string stderr, out string detail))
            return PluginActionResult.Fail("无法通过 SSH 连接设备（" + detail + "）");

        DiagTracer.Trace("Plugins", "已清空安装记录");
        return PluginActionResult.Success(Join(stdout, stderr));
    }

    // ------------------------------------------------------------------ 辅助

    /// <summary>dpkg 包名字符集：字母数字开头，后面可带 + . - _。</summary>
    private static bool IsSafePackageName(string name)
        => Regex.IsMatch(name ?? "", @"^[A-Za-z0-9][A-Za-z0-9+._-]{0,80}$");

    /// <summary>
    /// 要拼进 shell 的 deb 路径：必须是绝对路径、以 .deb 结尾，
    /// 且不能带引号 / $ / 反引号 / 通配符 / 命令分隔符。
    /// </summary>
    private static bool IsSafeRemoteDeb(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (!path.StartsWith("/", StringComparison.Ordinal)) return false;
        if (!path.EndsWith(".deb", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.IndexOfAny(UnsafeChars) >= 0) return false;
        return path.Length <= 400;
    }

    private static readonly char[] UnsafeChars =
        { '\'', '"', '$', '`', '\\', '\n', '\r', '\t', '*', '?', '[', ']', '{', '}', ';', '|', '&', '<', '>', '!', '#' };

    private static string NormalizeRemoteDir(string? dir)
    {
        string value = (dir ?? "").Trim().Replace('\\', '/');
        if (value.Length == 0 || value[0] != '/') return DefaultDebDir;
        if (value.IndexOfAny(new[] { '\'', '"', '$', '`', '\\', '\n', '\r', ';', '|', '&' }) >= 0) return DefaultDebDir;
        while (value.Length > 1 && value.EndsWith("/", StringComparison.Ordinal)) value = value.Substring(0, value.Length - 1);
        return value;
    }

    /// <summary>从输出里找 ##RC，判断每条命令的退出码。</summary>
    private static bool ParseReturnCodes(string log, out int failed)
    {
        failed = 0;
        bool seen = false;
        foreach (var raw in (log ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (!line.StartsWith("##RC ", StringComparison.Ordinal)) continue;
            seen = true;
            if (!int.TryParse(line.Substring(5).Trim(), out int code) || code != 0) failed++;
        }
        return seen && failed == 0;
    }

    private static string Join(string stdout, string stderr)
    {
        var sb = new StringBuilder((stdout ?? "").TrimEnd());
        string err = (stderr ?? "").Trim();
        if (err.Length > 0)
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(err);
        }
        return sb.ToString();
    }
}
