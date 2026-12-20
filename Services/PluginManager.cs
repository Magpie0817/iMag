using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

// ============================================================ 清单（plugin.json）

/// <summary>作者信息：JSON 里可以写 "author": "名字" 也可以写 {"name":"名字","contact":"..."}。</summary>
[JsonConverter(typeof(PluginAuthorConverter))]
public sealed class PluginAuthor
{
    public string Name { get; set; } = "";
    public string Contact { get; set; } = "";
}

public sealed class PluginAuthorConverter : JsonConverter<PluginAuthor>
{
    public override PluginAuthor Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return new PluginAuthor { Name = reader.GetString() ?? "" };
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var a = new PluginAuthor();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                var prop = reader.GetString() ?? "";
                reader.Read();
                if (reader.TokenType != JsonTokenType.String) { reader.Skip(); continue; }
                var val = reader.GetString() ?? "";
                if (prop.Equals("name", StringComparison.OrdinalIgnoreCase)) a.Name = val;
                else if (prop.Equals("contact", StringComparison.OrdinalIgnoreCase)) a.Contact = val;
            }
            return a;
        }
        reader.Skip();
        return new PluginAuthor();
    }

    public override void Write(Utf8JsonWriter writer, PluginAuthor value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("name", value?.Name ?? "");
        writer.WriteString("contact", value?.Contact ?? "");
        writer.WriteEndObject();
    }
}

/// <summary>插件在工具箱里注册的入口（小工具页面）。</summary>
public sealed class PluginToolDef
{
    public string Title { get; set; } = "";
    public string Glyph { get; set; } = "";
    public string Description { get; set; } = "";
    public bool ShowInToolbox { get; set; } = true;
}

/// <summary>插件页面描述：目前只支持 html（由宿主 WebView2 承载）。</summary>
public sealed class PluginPageDef
{
    public string Type { get; set; } = "html";
    public string Entry { get; set; } = "index.html";
}

/// <summary>插件可被 window.imag.run(actionId) 调用的动作；由宿主起进程执行，不注入宿主进程。</summary>
public sealed class PluginActionDef
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Run { get; set; } = "";
    public string[] Args { get; set; } = Array.Empty<string>();
    public bool Elevated { get; set; }
    public int TimeoutSec { get; set; }
}

/// <summary>插件包内文件哈希（可选；写了就校验）。</summary>
public sealed class PluginFileHash
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
}

/// <summary>
/// plugin.json（schema 2）：
///   { schema:2, id:"com.example.hello", name, version, author, description, category,
///     minAppVersion, permissions, tool:{...}, page:{type:"html", entry:"index.html"},
///     actions:[{id,label,run,args,elevated,timeoutSec}], files:[...] }
/// 兼容旧版扁平 plugin.json（imagxhci / 无 schema 字段）：有 id/name/author/version 即可读取。
/// </summary>
public sealed class PluginManifest
{
    public int Schema { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    [JsonConverter(typeof(PluginAuthorConverter))]
    public PluginAuthor Author { get; set; } = new();
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public string? Icon { get; set; }
    public string? Homepage { get; set; }
    public string? MinAppVersion { get; set; }
    public string[] Permissions { get; set; } = Array.Empty<string>();
    public PluginToolDef? Tool { get; set; }
    public PluginPageDef? Page { get; set; }
    public PluginActionDef[] Actions { get; set; } = Array.Empty<PluginActionDef>();
    public PluginFileHash[] Files { get; set; } = Array.Empty<PluginFileHash>();

    // 旧版 plugin.json 的字段（schema 2 不写进清单，走 .state.json）
    public string? Source { get; set; }
    public long InstalledTicks { get; set; }
}

/// <summary>导航到插件工具页时带上的参数（MultiTaskManager.EnsureLoaded 构造）。</summary>
public sealed class PluginToolNavigation
{
    public string PluginId { get; init; } = "";
    public string ToolId { get; init; } = "";
    public string? Udid { get; init; }
}

/// <summary>提供给 ToolRegistry 的插件工具注册信息。</summary>
public sealed class PluginToolRegistration
{
    public string PluginId { get; init; } = "";
    public string PluginName { get; init; } = "";
    public string Title { get; init; } = "";
    public string Glyph { get; init; } = "";
    public string Description { get; init; } = "";
    public bool ShowInToolbox { get; init; } = true;
    public string Author { get; init; } = "";
    public string Version { get; init; } = "";
}

// ============================================================ 已安装插件信息

/// <summary>一个已安装插件的展示信息。</summary>
public sealed class PluginInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Author { get; init; } = "";
    public string Version { get; init; } = "";
    public string Source { get; init; } = "";       // 内置 / 服务器 / 插件平台 / 本地安装
    public string Description { get; init; } = "";
    public string Dir { get; init; } = "";
    public long SizeBytes { get; init; }
    public DateTime InstalledAt { get; init; }

    // schema 2 扩展
    public int Schema { get; init; }
    public string Category { get; init; } = "";
    public string AuthorContact { get; init; } = "";
    public string[] Permissions { get; init; } = Array.Empty<string>();
    public bool HasTool { get; init; }
    public bool HasPage { get; init; }
    public string ToolTitle { get; init; } = "";
    public string ToolGlyph { get; init; } = "";
    public string ToolDescription { get; init; } = "";
    public bool ShowInToolbox { get; init; } = true;
    public string PageEntry { get; init; } = "";

    /// <summary>平台签名校验是否通过（内置/系统插件视为通过；本地安装、未签名或被放宽安装的为 false）。</summary>
    public bool Signed { get; init; } = true;
    /// <summary>被平台下架/撤回后由客户端禁用（不可运行、不可从工具箱打开，可卸载）。</summary>
    public bool Disabled { get; init; }
    public string DisabledReason { get; init; } = "";

    public bool IsSystem => string.Equals(Id, PluginManager.ImagXhciId, StringComparison.OrdinalIgnoreCase);
    /// <summary>是否可信（系统插件或已通过平台签名校验）。</summary>
    public bool IsVerified => IsSystem || Signed;
    /// <summary>当前开关下是否允许运行：已签名，或用户在「设置 → 隐私」开启了允许未签名插件。</summary>
    public bool CanRun => !Disabled && (IsVerified || AppSettings.Instance.AllowUnsignedPlugins);
}

/// <summary>插件平台（api/plugins?action=index|list|detail）里的一条插件记录。</summary>
public sealed class StorePluginEntry
{
    public string id { get; set; } = "";
    public string name { get; set; } = "";
    public string version { get; set; } = "";
    public string minAppVersion { get; set; } = "";
    public long size { get; set; }
    public string sha256 { get; set; } = "";
    /// <summary>平台对 id|version|sha256|size 的 ECDSA P-256 签名（base64，ASN.1 DER）。</summary>
    public string sig { get; set; } = "";
    public string sigAlg { get; set; } = "";
    public string url { get; set; } = "";
    public string changelog { get; set; } = "";
    public string summary { get; set; } = "";
    public string author { get; set; } = "";
    public string description { get; set; } = "";
    public string category { get; set; } = "";
    public string readme { get; set; } = "";
    public string homepage { get; set; } = "";
    public string[]? permissions { get; set; }
    public int downloads { get; set; }
    public string? publishedAt { get; set; }
    public List<StorePluginVersion>? versions { get; set; }
}

/// <summary>详情接口返回的历史版本。</summary>
public sealed class StorePluginVersion
{
    public string version { get; set; } = "";
    public string minAppVersion { get; set; } = "";
    public long size { get; set; }
    public string sha256 { get; set; } = "";
    public string sig { get; set; } = "";
    public string changelog { get; set; } = "";
    public string[]? permissions { get; set; }
    public string? publishedAt { get; set; }
}

/// <summary>下架/撤回的一条版本记录：已安装该版本的客户端应禁用该插件。</summary>
public sealed class StoreRevokedEntry
{
    public string id { get; set; } = "";
    public string version { get; set; } = "";
    public string reason { get; set; } = "";
    public string? at { get; set; }
}

/// <summary>整插件封禁：客户端应自动卸载该插件。</summary>
public sealed class StoreBlockedEntry
{
    public string id { get; set; } = "";
    public string reason { get; set; } = "";
    public string? at { get; set; }
}

/// <summary>客户端记录的撤回通知（设置 → 插件 顶部提示；可关闭）。</summary>
public sealed class PluginRevocationNotice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>removed = 已自动卸载；disabled = 已禁用。</summary>
    public string Action { get; set; } = "";
    public string Version { get; set; } = "";
    public string Reason { get; set; } = "";
    public long AtTicks { get; set; }
}

/// <summary>
/// 插件管理。
///
/// 目录：%LOCALAPPDATA%\iMag\Plugins\{id}\（plugin.json + 插件文件；.state.json 记录来源/安装时间）。
/// 第三方插件（schema 2）：
///   · 页面：index.html 等纯 HTML/CSS/JS，由 PluginToolPage（WebView2）承载，只能通过 window.imag 拿数据；
///   · 动作：插件自带 exe / ps1 / bat，由宿主按清单起子进程；dll 只能作为自己 exe 的依赖，不加载进宿主进程；
///   · 安装：InstallFromZipAsync（本地 zip / 开发者调试）或插件平台下载（sha256 校验）；
///   · 更新：CheckStoreUpdatesAsync 拉 /api/plugins?action=index，比对版本后下载安装。
///
/// 内置 imagxhci 插件（旧版扁平 plugin.json + 驱动文件）继续走原来的三路来源：
///   1) 随包内置（Tools/imagxhci）→ 首次运行自动铺到插件目录；
///   2) 服务器最新版（{ApiBaseUrl}/dl/pwn/{chip}/manifest.json）→ 联网时自动更新；
///   3) 卸载后再用 PwnDFU：重新从服务器下载（离线则退回内置包）。
/// </summary>
public static class PluginManager
{
    public const string ImagXhciId = "imagxhci";
    public const string DefaultChip = "8950";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

    /// <summary>imagxhci 插件的全部文件（脚本按所在目录找同目录的驱动与 forcebind）。</summary>
    public static readonly string[] ImagXhciFiles =
    {
        "imagxhci.sys", "imagxhci.inf", "imagxhci.cat", "forcebind.exe",
        "install-driver.app.ps1", "restore-usbxhci.ps1",
    };

    private const string MetaFile = "plugin.json";
    private const string StateFile = ".state.json";
    private const string MarkerFile = ".provisioned";

    // 安装限制：防止 zip 炸弹 / 路径穿越
    private const int MaxZipBytes = 64 * 1024 * 1024;
    private const int MaxEntries = 4000;
    private const long MaxUncompressedBytes = 256L * 1024 * 1024;

    private static readonly Regex IdRx = new(@"^[a-z0-9][a-z0-9._-]{2,63}$", RegexOptions.Compiled);
    private static readonly Regex VerRx = new(@"^[0-9A-Za-z][0-9A-Za-z.+_-]{0,31}$", RegexOptions.Compiled);
    private static readonly Regex ActionIdRx = new(@"^[A-Za-z0-9_.-]{1,32}$", RegexOptions.Compiled);
    private static readonly Regex GlyphRx = new(@"^[0-9A-Fa-f]{4}$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions PrettyOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed class PluginState
    {
        public string Source { get; set; } = "";
        public long InstalledTicks { get; set; }
        public string Sha256 { get; set; } = "";
        /// <summary>安装时平台签名校验是否通过。</summary>
        public bool Signed { get; set; }
        public string Signature { get; set; } = "";
        /// <summary>被平台下架/撤回后禁用。</summary>
        public bool Disabled { get; set; }
        public string DisabledReason { get; set; } = "";
        public long DisabledTicks { get; set; }
    }

    /// <summary>
    /// 插件平台签名公钥（ECDSA P-256，SubjectPublicKeyInfo DER 的 base64）。
    /// 对应私钥只存在于服务器数据卷（/var/lib/imag-data/keys/plugin_sign_ec_private.pem）。
    /// </summary>
    private const string StorePublicKeySpkiB64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE55vRmj/VcDl5t+6ZW78ZqAIn6eTD" +
        "2nAN53pJrfq+zrykLWkHGq/waDNvy6cBvUd0RZMK/LK78TLRwKJFbrvGAQ==";

    private const string NoticeFile = ".notices.json";

    public static string BundledDir => Path.Combine(AppContext.BaseDirectory, "Tools", "imagxhci");

    public static string RootDir
    {
        get
        {
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag", "Plugins");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    public static string DirFor(string id) => Path.Combine(RootDir, id);

    /// <summary>插件的可写数据目录（%LOCALAPPDATA%\iMag\PluginData\{id}），动作进程通过 IMAG_DATA_DIR 拿到。</summary>
    public static string PluginDataDir(string id)
    {
        var safe = IsValidId(id) ? id : "unknown";
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag", "PluginData", safe);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static bool IsValidId(string? id) => !string.IsNullOrEmpty(id) && IdRx.IsMatch(id);

    // ------------------------------------------------------------------ 清单 / 状态读写

    private static PluginManifest? ReadManifestFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path, Encoding.UTF8), JsonOpts);
        }
        catch { return null; }
    }

    private static PluginState? ReadState(string dir)
    {
        try
        {
            var p = Path.Combine(dir, StateFile);
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<PluginState>(File.ReadAllText(p, Encoding.UTF8), JsonOpts);
        }
        catch { return null; }
    }

    private static void WriteState(string dir, PluginState st)
    {
        try
        {
            File.WriteAllText(Path.Combine(dir, StateFile), JsonSerializer.Serialize(st, PrettyOpts), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "写插件状态失败: " + ex.Message);
        }
    }

    private static PluginManifest? ReadBundledManifest() => ReadManifestFile(Path.Combine(BundledDir, MetaFile));

    /// <summary>读取已安装插件的原始清单（PluginToolPage 运行时用；路径已做校验）。</summary>
    public static PluginManifest? GetManifest(string id)
    {
        if (!IsValidId(id)) return null;
        return ReadManifestFile(Path.Combine(DirFor(id), MetaFile));
    }

    private static string NormalizeGlyph(string? raw)
    {
        const string def = "\uE8A9";
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return def;
        if (GlyphRx.IsMatch(s))
        {
            try { return char.ConvertFromUtf32(Convert.ToInt32(s, 16)); } catch { return def; }
        }
        if (s.Length <= 2) return s;
        return def;
    }

    // ------------------------------------------------------------------ 查询

    private static PluginInfo? BuildInfo(string id, PluginManifest m, PluginState? st)
    {
        var dir = DirFor(id);

        // 内置 imagxhci：文件必须齐全（沿用旧规则）
        if (string.Equals(id, ImagXhciId, StringComparison.OrdinalIgnoreCase) && m.Schema < 2)
        {
            foreach (var f in ImagXhciFiles)
                if (!File.Exists(Path.Combine(dir, f))) return null;
        }

        var pageEntry = "";
        var hasPage = false;
        if (m.Page != null && !string.IsNullOrWhiteSpace(m.Page.Entry) &&
            TryNormalizeRelative(m.Page.Entry, out var rel) &&
            File.Exists(Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar))))
        {
            var ptype = (m.Page.Type ?? "html").Trim().ToLowerInvariant();
            if (ptype == "" || ptype == "html")
            {
                pageEntry = rel;
                hasPage = true;
            }
        }

        var hasTool = m.Tool != null && hasPage;
        var toolTitle = hasTool ? (string.IsNullOrWhiteSpace(m.Tool!.Title) ? m.Name : m.Tool!.Title.Trim()) : "";
        var toolGlyph = hasTool ? NormalizeGlyph(m.Tool!.Glyph) : "";
        var toolDesc = hasTool
            ? (string.IsNullOrWhiteSpace(m.Tool!.Description) ? m.Description : m.Tool!.Description)
            : "";
        var showInToolbox = hasTool && m.Tool!.ShowInToolbox;

        long size = 0;
        try
        {
            foreach (var fi in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
                size += fi.Length;
        }
        catch { }

        var installedTicks = st?.InstalledTicks ?? m.InstalledTicks;
        var source = !string.IsNullOrWhiteSpace(st?.Source) ? st!.Source
                   : !string.IsNullOrWhiteSpace(m.Source) ? m.Source!
                   : "";

        return new PluginInfo
        {
            Id = string.IsNullOrWhiteSpace(m.Id) ? id : m.Id,
            Name = string.IsNullOrWhiteSpace(m.Name) ? id : m.Name,
            Author = m.Author?.Name ?? "",
            AuthorContact = m.Author?.Contact ?? "",
            Version = m.Version ?? "",
            Source = source,
            Description = m.Description ?? "",
            Category = m.Category ?? "",
            Permissions = m.Permissions ?? Array.Empty<string>(),
            Schema = m.Schema,
            Dir = dir,
            SizeBytes = size,
            InstalledAt = installedTicks > 0
                ? new DateTime(installedTicks, DateTimeKind.Utc).ToLocalTime()
                : DateTime.Now,
            HasTool = hasTool,
            HasPage = hasPage,
            ToolTitle = toolTitle,
            ToolGlyph = toolGlyph,
            ToolDescription = toolDesc,
            ShowInToolbox = showInToolbox,
            PageEntry = pageEntry,
            Signed = st != null ? st.Signed : m.Schema < 2,
            Disabled = st?.Disabled ?? false,
            DisabledReason = st?.DisabledReason ?? "",
        };
    }

    private static PluginInfo? LoadInstalled(string id)
    {
        try
        {
            if (!IsValidId(id)) return null;
            var dir = DirFor(id);
            if (!Directory.Exists(dir)) return null;
            var m = ReadManifestFile(Path.Combine(dir, MetaFile));
            if (m == null) return null;
            return BuildInfo(id, m, ReadState(dir));
        }
        catch { return null; }
    }

    /// <summary>某个已安装插件（任意 id）；不存在或清单损坏返回 null。</summary>
    public static PluginInfo? GetInstalled(string id) => LoadInstalled(id);

    /// <summary>当前已安装的插件列表（imagxhci + 所有第三方插件）。</summary>
    public static List<PluginInfo> Installed()
    {
        var list = new List<PluginInfo>();
        try
        {
            foreach (var dir in Directory.GetDirectories(RootDir))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith(".", StringComparison.Ordinal)) continue;   // .tmp-* / .old 等
                var p = LoadInstalled(name);
                if (p != null) list.Add(p);
            }
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "扫描插件目录失败: " + ex.Message);
        }
        return list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>提供给工具箱的插件小工具列表。</summary>
    public static List<PluginToolRegistration> GetPluginTools()
    {
        var tools = new List<PluginToolRegistration>();
        foreach (var p in Installed())
        {
            if (!p.HasTool || !p.HasPage) continue;
            if (!p.CanRun) continue;   // 被平台下架禁用，或未签名且用户未开启「允许安装未签名插件」
            tools.Add(new PluginToolRegistration
            {
                PluginId = p.Id,
                PluginName = p.Name,
                Title = p.ToolTitle,
                Glyph = p.ToolGlyph,
                Description = p.ToolDescription,
                ShowInToolbox = p.ShowInToolbox,
                Author = p.Author,
                Version = p.Version,
            });
        }
        return tools;
    }

    // ------------------------------------------------------------------ 内置 / 卸载 / 首次铺装

    /// <summary>把随包内置的 imagxhci 铺到插件目录（来源=内置）。</summary>
    public static bool InstallFromBundle()
    {
        try
        {
            var src = BundledDir;
            if (!Directory.Exists(src)) return false;
            foreach (var f in ImagXhciFiles)
                if (!File.Exists(Path.Combine(src, f))) return false;

            var dst = DirFor(ImagXhciId);
            Directory.CreateDirectory(dst);
            foreach (var f in ImagXhciFiles)
                File.Copy(Path.Combine(src, f), Path.Combine(dst, f), overwrite: true);

            var meta = ReadBundledManifest() ?? new PluginManifest { Id = ImagXhciId, Author = new() { Name = "iMag" } };
            meta.Id = ImagXhciId;
            meta.Name = string.IsNullOrWhiteSpace(meta.Name) ? ImagXhciId : meta.Name;
            meta.Source = "内置";
            meta.InstalledTicks = DateTime.UtcNow.Ticks;
            File.WriteAllText(Path.Combine(dst, MetaFile),
                JsonSerializer.Serialize(meta, PrettyOpts));
            return true;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "内置安装失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>卸载插件（删掉插件目录）。</summary>
    public static bool Uninstall(string id)
    {
        try
        {
            if (!IsValidId(id)) return false;
            var dir = DirFor(id);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            return !Directory.Exists(dir);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "卸载失败: " + ex.Message);
            return false;
        }
    }

    private static string MarkerPath => Path.Combine(RootDir, MarkerFile);
    private static bool IsProvisioned => File.Exists(MarkerPath);
    private static void MarkProvisioned()
    {
        try { File.WriteAllText(MarkerPath, DateTime.Now.ToString("o")); } catch { }
    }

    /// <summary>
    /// 启动时调用（联网前已过隐私闸门）：
    ///   - 首次运行：铺一份内置包并写标记（之后即使卸载也不会再自动铺，等 PwnDFU 重新下载）；
    ///   - 已安装：静默检查服务器版本，有新版自动下载更新（来源改为服务器）。
    /// </summary>
    public static async Task AutoProvisionAsync(CancellationToken ct = default)
    {
        try
        {
            if (GetInstalled(ImagXhciId) == null && !IsProvisioned)
            {
                if (InstallFromBundle()) MarkProvisioned();
            }

            if (GetInstalled(ImagXhciId) != null)
                await TryUpdateFromServerAsync(DefaultChip, null, ct).ConfigureAwait(false);
        }
        catch { }
    }

    // ------------------------------------------------------------------ 从 zip 安装（本地 / 插件平台）

    private static bool TryNormalizeRelative(string? raw, out string norm)
    {
        norm = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Replace('\\', '/').Trim();
        if (s.Length == 0 || s.StartsWith("/") || s.Contains(':')) return false;
        var parts = s.Split('/');
        foreach (var p in parts)
        {
            if (p.Length == 0 || p == "." || p == "..") return false;
        }
        norm = s;
        return true;
    }

    private static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static int CompareVersionLists(int[] a, int[] b)
    {
        int n = Math.Max(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            int x = i < a.Length ? a[i] : 0;
            int y = i < b.Length ? b[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    private static int[]? ParseVersion(string? v)
    {
        var s = (v ?? "").Trim().TrimStart('v', 'V');
        if (s.Length == 0) return null;
        var list = new List<int>();
        foreach (var part in s.Split('.'))
        {
            int end = 0;
            while (end < part.Length && char.IsDigit(part[end])) end++;
            if (end == 0) break;
            if (!int.TryParse(part.AsSpan(0, end), out var n)) return null;
            list.Add(n);
        }
        return list.Count == 0 ? null : list.ToArray();
    }

    /// <summary>语义化比较（只比点分数字：1.2.10 > 1.2.9）；无法解析时按字符串比较。</summary>
    public static int CompareVersions(string? a, string? b)
    {
        var pa = ParseVersion(a);
        var pb = ParseVersion(b);
        if (pa != null && pb != null) return CompareVersionLists(pa, pb);
        return string.Compare(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
    }

    private static string ValidateAndNormalizeManifest(PluginManifest m, string root)
    {
        if (m.Schema != 2) return "plugin.json 缺少 \"schema\": 2";
        if (!IsValidId(m.Id)) return "插件 id 不合法（3-64 位小写字母/数字/._-，如 com.example.mytool）";
        if (string.Equals(m.Id, ImagXhciId, StringComparison.OrdinalIgnoreCase))
            return "不能使用保留的插件 id：" + ImagXhciId;
        var ver = (m.Version ?? "").Trim();
        if (!VerRx.IsMatch(ver)) return "version 不合法（如 1.0.0）";
        m.Version = ver;
        m.Name = (m.Name ?? "").Trim();
        if (m.Name.Length == 0) return "name 不能为空";
        if (m.Name.Length > 64) m.Name = m.Name[..64];
        m.Description = (m.Description ?? "").Trim();
        if (m.Description.Length > 300) m.Description = m.Description[..300];
        m.Category = string.IsNullOrWhiteSpace(m.Category) ? "other" : m.Category.Trim();
        m.Permissions ??= Array.Empty<string>();

        // 最低 app 版本
        if (!string.IsNullOrWhiteSpace(m.MinAppVersion))
        {
            var cur = BuildVersion.Version;
            var pcur = ParseVersion(cur);
            var pmin = ParseVersion(m.MinAppVersion);
            if (pcur != null && pmin != null && CompareVersionLists(pcur, pmin) < 0)
                return $"该插件需要 iMag {m.MinAppVersion} 或更高版本（当前 {cur}）";
        }

        // 页面
        if (m.Page != null)
        {
            var ptype = (m.Page.Type ?? "html").Trim().ToLowerInvariant();
            if (ptype != "" && ptype != "html") return "page.type 目前只支持 html";
            if (!TryNormalizeRelative(m.Page.Entry, out var entry)) return "page.entry 路径不合法";
            var ext = Path.GetExtension(entry).ToLowerInvariant();
            if (ext != ".html" && ext != ".htm") return "page.entry 必须是 .html 文件";
            var full = Path.GetFullPath(Path.Combine(root, entry.Replace('/', Path.DirectorySeparatorChar)));
            var rootFull = Path.GetFullPath(root);
            if (!full.StartsWith(rootFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                return "page.entry 路径越界";
            if (!File.Exists(full)) return "找不到插件页面：" + entry;
            m.Page.Type = "html";
            m.Page.Entry = entry;
        }
        else
        {
            m.Tool = null;   // 没有页面就不注册工具
        }

        if (m.Tool != null)
        {
            m.Tool.Title = string.IsNullOrWhiteSpace(m.Tool.Title) ? m.Name : m.Tool.Title.Trim();
            if (m.Tool.Title.Length > 32) m.Tool.Title = m.Tool.Title[..32];
            m.Tool.Description = (m.Tool.Description ?? "").Trim();
            if (m.Tool.Description.Length > 200) m.Tool.Description = m.Tool.Description[..200];
        }

        // 动作
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in m.Actions ?? Array.Empty<PluginActionDef>())
        {
            if (a == null) return "actions 里有空项";
            a.Id = (a.Id ?? "").Trim();
            if (!ActionIdRx.IsMatch(a.Id)) return "action.id 不合法：" + a.Id;
            if (!seen.Add(a.Id)) return "action.id 重复：" + a.Id;
            a.Label = (a.Label ?? "").Trim();
            if (a.Label.Length == 0) a.Label = a.Id;
            if (!TryNormalizeRelative(a.Run, out var runRel)) return $"action {a.Id} 的 run 路径不合法";
            var full = Path.GetFullPath(Path.Combine(root, runRel.Replace('/', Path.DirectorySeparatorChar)));
            var rootFull = Path.GetFullPath(root);
            if (!full.StartsWith(rootFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                return $"action {a.Id} 的 run 路径越界";
            if (!File.Exists(full)) return $"找不到动作文件：{a.Run}";
            a.Run = runRel;
            a.Args ??= Array.Empty<string>();
            if (a.TimeoutSec <= 0) a.TimeoutSec = 120;
            if (a.TimeoutSec > 3600) a.TimeoutSec = 3600;
        }
        m.Actions ??= Array.Empty<PluginActionDef>();

        // 文件哈希（写了就校验）
        foreach (var f in m.Files ?? Array.Empty<PluginFileHash>())
        {
            if (f == null) continue;
            if (!TryNormalizeRelative(f.Path, out var rel)) return "files 里有非法路径";
            var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) return "files 里列出的文件不存在：" + f.Path;
            if (f.Size > 0 && new FileInfo(full).Length != f.Size) return "文件大小与清单不符：" + f.Path;
            if (!string.IsNullOrWhiteSpace(f.Sha256))
            {
                var actual = Sha256File(full);
                if (!string.Equals(actual, f.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    return "文件哈希与清单不符：" + f.Path;
            }
        }
        return "";
    }

    /// <summary>
    /// 从本地 zip 安装 / 升级插件（也可用于插件平台下载后的安装）。
    /// 校验：路径穿越、大小限制、manifest 合法性、动作/页面/哈希；原子替换旧版本。
    /// </summary>
    public static async Task<(bool Ok, string Message)> InstallFromZipAsync(
        string zipPath, string source = "本地安装", IProgress<string>? progress = null,
        CancellationToken ct = default, bool signatureValid = false, string signature = "")
    {
        var tempRoot = Path.Combine(RootDir, ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
                return (false, "找不到插件包");
            if (!signatureValid && !AppSettings.Instance.AllowUnsignedPlugins)
                return (false, "该插件没有通过平台签名校验。如确实要安装未签名插件，请先到 设置 → 隐私 开启「允许安装未签名插件」。");
            var fi = new FileInfo(zipPath);
            if (fi.Length <= 0 || fi.Length > MaxZipBytes)
                return (false, "插件包过大（上限 64 MB）");

            Directory.CreateDirectory(tempRoot);
            progress?.Report("正在解压…");

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                int count = 0;
                long total = 0;
                var entries = new List<(ZipArchiveEntry Entry, string Rel)>();
                foreach (var e in zip.Entries)
                {
                    var rawName = e.FullName ?? "";
                    if (rawName.EndsWith("/", StringComparison.Ordinal) || rawName.EndsWith("\\", StringComparison.Ordinal))
                        continue;   // 目录项
                    if (string.IsNullOrEmpty(e.Name)) continue;
                    count++;
                    if (count > MaxEntries) return (false, "插件包文件数量过多");
                    if (!TryNormalizeRelative(rawName, out var rel)) return (false, "插件包包含非法路径：" + rawName);
                    if (e.Length > MaxUncompressedBytes || (total += e.Length) > MaxUncompressedBytes)
                        return (false, "插件包解压后体积过大");
                    entries.Add((e, rel));
                }
                if (entries.Count == 0) return (false, "插件包是空的");

                foreach (var (e, rel) in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var dst = Path.GetFullPath(Path.Combine(tempRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                    if (!dst.StartsWith(tempRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase))
                        return (false, "插件包包含非法路径");
                    var dir = Path.GetDirectoryName(dst);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    await using var src = e.Open();
                    await using var outFs = File.Create(dst);
                    await src.CopyToAsync(outFs, ct).ConfigureAwait(false);
                }
            }

            // 允许 zip 里再套一层总目录
            var root = tempRoot;
            if (!File.Exists(Path.Combine(root, MetaFile)))
            {
                var sub = Directory.GetDirectories(root);
                if (sub.Length == 1 && File.Exists(Path.Combine(sub[0], MetaFile))) root = sub[0];
                else return (false, "插件包根目录缺少 plugin.json");
            }
            var manifest = ReadManifestFile(Path.Combine(root, MetaFile));
            if (manifest == null) return (false, "plugin.json 不是有效的 JSON");
            manifest.Author ??= new PluginAuthor();

            progress?.Report("正在校验清单…");
            var err = ValidateAndNormalizeManifest(manifest, root);
            if (err.Length > 0) return (false, err);

            // 写安装状态（清单保持原样，便于升级时对比 / 之后校验）
            var state = new PluginState
            {
                Source = source,
                InstalledTicks = DateTime.UtcNow.Ticks,
                Sha256 = Sha256File(zipPath),
                Signed = signatureValid,
                Signature = signature ?? "",
            };
            await File.WriteAllTextAsync(Path.Combine(root, StateFile),
                JsonSerializer.Serialize(state, PrettyOpts), Encoding.UTF8, ct).ConfigureAwait(false);

            progress?.Report("正在安装…");
            var target = DirFor(manifest.Id);
            var backup = target + ".old";
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            if (Directory.Exists(target)) Directory.Move(target, backup);
            try
            {
                Directory.Move(root, target);
            }
            catch
            {
                if (Directory.Exists(backup) && !Directory.Exists(target))
                    Directory.Move(backup, target);
                throw;
            }
            if (Directory.Exists(backup)) Directory.Delete(backup, true);

            DiagTracer.Trace("Plugin", $"已安装 {manifest.Id} {manifest.Version}（来源 {source}）");
            return (true, $"已安装 {manifest.Name} {manifest.Version}");
        }
        catch (OperationCanceledException)
        {
            return (false, "已取消");
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "zip 安装失败: " + ex.Message);
            return (false, "安装失败：" + ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    // ------------------------------------------------------------------ 插件平台（在线索引 / 更新）

    private sealed class StoreIndexDoc
    {
        public bool ok { get; set; }
        public List<StorePluginEntry>? plugins { get; set; }
        public List<StoreRevokedEntry>? revoked { get; set; }
        public List<StoreBlockedEntry>? blocked { get; set; }
    }

    private sealed class StoreListDoc
    {
        public bool ok { get; set; }
        public int total { get; set; }
        public List<StorePluginEntry>? items { get; set; }
    }

    private sealed class StoreDetailDoc
    {
        public bool ok { get; set; }
        public StorePluginEntry? plugin { get; set; }
    }

    private static async Task<StoreIndexDoc?> FetchStoreIndexAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            ClientInfo.Apply(client);
            var json = await client.GetStringAsync(baseUrl + "/api/plugins?action=index", ct).ConfigureAwait(false);
            var doc = JsonSerializer.Deserialize<StoreIndexDoc>(json, JsonOpts);
            return doc != null && doc.ok ? doc : null;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "获取插件平台索引失败: " + ex.Message);
            return null;
        }
    }

    // ------------------------------------------------------------------ 平台签名校验

    /// <summary>平台签名覆盖的规范化串：imag-plugin-v1|{id}|{version}|{sha256小写}|{size}（与服务端一致）。</summary>
    public static string StoreSignPayload(string id, string version, string sha256, long size)
        => $"imag-plugin-v1|{id}|{version}|{(sha256 ?? "").ToLowerInvariant()}|{size}";

    /// <summary>校验平台对插件包元数据的 ECDSA P-256 签名（sig 为 ASN.1 DER 的 base64）。</summary>
    public static bool VerifyStoreSignature(string id, string version, string sha256, long size, string? sigB64)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sigB64) || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version)) return false;
            var sig = Convert.FromBase64String(sigB64.Trim());
            var data = Encoding.UTF8.GetBytes(StoreSignPayload(id, version, sha256 ?? "", size));
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(StorePublicKeySpkiB64), out _);
            return ec.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "插件签名校验异常: " + ex.Message);
            return false;
        }
    }

    /// <summary>校验索引/市场条目里带的平台签名。</summary>
    public static bool VerifyStoreSignature(StorePluginEntry? e)
        => e != null && VerifyStoreSignature(e.id, e.version, e.sha256, e.size, e.sig);

    /// <summary>当前平台公钥（base64 SPKI）。</summary>
    public static string StorePublicKeyB64 => StorePublicKeySpkiB64;

    // ------------------------------------------------------------------ 插件市场（浏览 / 详情 / 举报）

    /// <summary>插件市场列表（支持搜索 / 分类 / 分页）。</summary>
    public static async Task<(bool Ok, string Message, int Total, List<StorePluginEntry> Items)> FetchMarketAsync(
        string query = "", string category = "", int limit = 60, int offset = 0, CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed) return (false, "在线功能已停用", 0, new List<StorePluginEntry>());
        var baseUrl = BaseUrl;
        if (baseUrl == null) return (false, "未配置服务器", 0, new List<StorePluginEntry>());
        try
        {
            var url = $"{baseUrl}/api/plugins?action=list&limit={limit}&offset={offset}";
            if (!string.IsNullOrWhiteSpace(query)) url += "&q=" + Uri.EscapeDataString(query.Trim());
            if (!string.IsNullOrWhiteSpace(category) && category != "all") url += "&category=" + Uri.EscapeDataString(category);
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            ClientInfo.Apply(client);
            var json = await client.GetStringAsync(url, ct).ConfigureAwait(false);
            var doc = JsonSerializer.Deserialize<StoreListDoc>(json, JsonOpts);
            if (doc == null || !doc.ok) return (false, "获取插件市场失败", 0, new List<StorePluginEntry>());
            return (true, "", doc.total, doc.items ?? new List<StorePluginEntry>());
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "获取插件市场失败: " + ex.Message);
            return (false, "连不上服务器，请稍后重试", 0, new List<StorePluginEntry>());
        }
    }

    /// <summary>插件详情（含 README、版本历史、各版本签名）。</summary>
    public static async Task<StorePluginEntry?> FetchMarketDetailAsync(string id, CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed) return null;
        var baseUrl = BaseUrl;
        if (baseUrl == null || string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            ClientInfo.Apply(client);
            var url = $"{baseUrl}/api/plugins?action=detail&id={Uri.EscapeDataString(id)}";
            var json = await client.GetStringAsync(url, ct).ConfigureAwait(false);
            var doc = JsonSerializer.Deserialize<StoreDetailDoc>(json, JsonOpts);
            return doc?.plugin;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "获取插件详情失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>举报插件（需要已登录 iMag 账号；同一账号对同一插件 24 小时内只记一次）。</summary>
    public static async Task<(bool Ok, string Message)> ReportPluginAsync(
        string id, string version, string reason, string detail, CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed) return (false, "在线功能已停用");
        var baseUrl = BaseUrl;
        if (baseUrl == null) return (false, "未配置服务器");
        var token = "";
        try { token = AccountService.Instance.GetAccessToken(AccountProvider.Passport) ?? ""; } catch { }
        if (string.IsNullOrEmpty(token)) return (false, "举报前请先在账号中心登录 iMag 账号");
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            ClientInfo.Apply(client);
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["action"] = "report",
                ["token"] = token,
                ["id"] = id,
                ["version"] = version ?? "",
                ["reason"] = string.IsNullOrWhiteSpace(reason) ? "other" : reason,
                ["detail"] = detail ?? "",
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync(baseUrl + "/api/plugins", content, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            if (ok)
            {
                bool duplicate = root.TryGetProperty("duplicate", out var dup) && dup.ValueKind == JsonValueKind.True;
                return (true, duplicate ? "你已经举报过该插件，我们会在核实后处理。" : "举报已提交，感谢反馈。");
            }
            var msg = root.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
            return (false, string.IsNullOrWhiteSpace(msg) ? "举报失败，请稍后重试" : msg);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "举报失败: " + ex.Message);
            return (false, "举报失败，请检查网络后重试");
        }
    }

    private static string ResolveStoreUrl(string baseUrl, string url)
    {
        var u = (url ?? "").Trim();
        if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return u;
        return baseUrl + (u.StartsWith("/") ? u : "/" + u);
    }

    /// <summary>
    /// 下载插件平台上的包并校验：大小 → sha256 → 平台签名。
    /// 签名无效时：未开启「允许安装未签名插件」→ 拒绝；开启后放行并标记 Signed=false。
    /// </summary>
    private static async Task<(string? Path, bool Signed, string Error)> DownloadStoreZipAsync(
        string baseUrl, StorePluginEntry e, CancellationToken ct)
    {
        try
        {
            var url = ResolveStoreUrl(baseUrl, e.url);
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
            ClientInfo.Apply(client);
            var bytes = await client.GetByteArrayAsync(url, ct).ConfigureAwait(false);
            if (e.size > 0 && bytes.Length != e.size)
            {
                DiagTracer.Trace("Plugin", $"下载大小不符 {e.id} {e.version}: {bytes.Length} != {e.size}");
                return (null, false, "下载失败：插件包大小不符");
            }
            if (string.IsNullOrWhiteSpace(e.sha256))
            {
                DiagTracer.Trace("Plugin", $"索引缺少 sha256 {e.id} {e.version}");
                return (null, false, "下载失败：插件信息不完整");
            }
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(actual, e.sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                DiagTracer.Trace("Plugin", $"sha256 校验失败 {e.id} {e.version}");
                return (null, false, "下载失败：插件包校验不符（可能被篡改）");
            }
            bool signed = VerifyStoreSignature(e.id, e.version, e.sha256, e.size, e.sig);
            if (!signed)
            {
                DiagTracer.Trace("Plugin", $"平台签名校验失败 {e.id} {e.version}");
                if (!AppSettings.Instance.AllowUnsignedPlugins)
                    return (null, false, "平台签名校验未通过（插件可能被篡改或来源不明）。如确需安装，请先到 设置 → 隐私 开启「允许安装未签名插件」。");
            }
            var tmp = Path.Combine(Path.GetTempPath(), "imag-plugin-" + Guid.NewGuid().ToString("N") + ".zip");
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            return (tmp, signed, "");
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", $"下载插件失败 {e.id}: {ex.Message}");
            return (null, false, "下载失败，请检查网络后重试");
        }
    }

    /// <summary>
    /// 启动 / 打开设置页时调用：
    ///   1) 同步平台撤回信息（整插件封禁 → 自动卸载；版本下架 → 禁用当前版本；恢复上架的 → 解除禁用）；
    ///   2) 已安装的第三方插件有新版本且校验通过 → 静默更新。
    /// </summary>
    public static async Task<int> CheckStoreUpdatesAsync(CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed) return 0;
        // 没有装任何第三方插件就不用联网查更新
        if (!Installed().Any(p => !p.IsSystem)) return 0;
        var baseUrl = BaseUrl;
        if (baseUrl == null) return 0;
        var doc = await FetchStoreIndexAsync(baseUrl, ct).ConfigureAwait(false);
        if (doc == null) return 0;

        ApplyRevocations(doc);

        var entries = doc.plugins ?? new List<StorePluginEntry>();
        if (entries.Count == 0) return 0;

        int updated = 0;
        foreach (var e in entries)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(e.id) || !IsValidId(e.id)) continue;
                if (string.Equals(e.id, ImagXhciId, StringComparison.OrdinalIgnoreCase)) continue;
                var cur = GetInstalled(e.id);
                if (cur == null) continue;
                if (CompareVersions(e.version, cur.Version) <= 0) continue;

                var (tmp, signed, _) = await DownloadStoreZipAsync(baseUrl, e, ct).ConfigureAwait(false);
                if (tmp == null) continue;
                try
                {
                    var (ok, msg) = await InstallFromZipAsync(tmp, "插件平台", null, ct, signed, signed ? e.sig : "").ConfigureAwait(false);
                    if (ok) updated++;
                    DiagTracer.Trace("Plugin", $"更新 {e.id} {cur.Version} → {e.version}: {(ok ? "成功" : msg)}");
                }
                finally
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("Plugin", $"检查更新异常 {e.id}: {ex.Message}");
            }
        }
        return updated;
    }

    /// <summary>从插件平台安装（或更新）指定 id 的插件（旧入口；内部从索引找到条目后走 InstallStoreEntryAsync）。</summary>
    public static async Task<(bool Ok, string Message)> InstallFromStoreAsync(string id, CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed) return (false, "在线功能已停用");
        var baseUrl = BaseUrl;
        if (baseUrl == null) return (false, "未配置服务器");
        var doc = await FetchStoreIndexAsync(baseUrl, ct).ConfigureAwait(false);
        var e = doc?.plugins?.FirstOrDefault(x => string.Equals(x.id, id, StringComparison.OrdinalIgnoreCase));
        if (e == null) return (false, "插件平台里没有找到该插件");
        return await InstallStoreEntryAsync(e, ct).ConfigureAwait(false);
    }

    /// <summary>按市场 / 详情里的一条插件记录安装或更新：下载 → 校验大小、sha256、平台签名 → 安装。</summary>
    public static async Task<(bool Ok, string Message)> InstallStoreEntryAsync(StorePluginEntry e, CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed) return (false, "在线功能已停用");
        var baseUrl = BaseUrl;
        if (baseUrl == null) return (false, "未配置服务器");
        if (e == null || string.IsNullOrWhiteSpace(e.id) || !IsValidId(e.id)) return (false, "插件信息不合法");
        if (string.Equals(e.id, ImagXhciId, StringComparison.OrdinalIgnoreCase)) return (false, "不能覆盖系统插件");
        var cur = GetInstalled(e.id);
        if (cur != null && !cur.Disabled && CompareVersions(cur.Version, e.version) >= 0)
            return (true, "已是最新版本");
        var (tmp, signed, err) = await DownloadStoreZipAsync(baseUrl, e, ct).ConfigureAwait(false);
        if (tmp == null) return (false, string.IsNullOrEmpty(err) ? "下载失败" : err);
        try
        {
            return await InstallFromZipAsync(tmp, "插件平台", null, ct, signed, signed ? e.sig : "").ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    // ------------------------------------------------------------------ 撤回同步 / 通知

    /// <summary>读取本地保存的撤回通知（设置 → 插件 顶部提示用）。</summary>
    public static List<PluginRevocationNotice> LoadNotices()
    {
        try
        {
            var p = Path.Combine(RootDir, NoticeFile);
            if (!File.Exists(p)) return new List<PluginRevocationNotice>();
            return JsonSerializer.Deserialize<List<PluginRevocationNotice>>(File.ReadAllText(p, Encoding.UTF8), JsonOpts)
                   ?? new List<PluginRevocationNotice>();
        }
        catch { return new List<PluginRevocationNotice>(); }
    }

    public static void ClearNotices()
    {
        try
        {
            var p = Path.Combine(RootDir, NoticeFile);
            if (File.Exists(p)) File.Delete(p);
        }
        catch { }
    }

    private static void SaveNotices(List<PluginRevocationNotice> list)
    {
        try
        {
            var p = Path.Combine(RootDir, NoticeFile);
            if (list.Count == 0) { if (File.Exists(p)) File.Delete(p); return; }
            if (list.Count > 20) list = list.GetRange(list.Count - 20, 20);
            File.WriteAllText(p, JsonSerializer.Serialize(list, PrettyOpts), Encoding.UTF8);
        }
        catch { }
    }

    /// <summary>
    /// 应用平台撤回信息：
    ///   · blocked（整插件下架/封禁）→ 直接卸载并记通知；
    ///   · revoked 版本 = 已安装版本 → 禁用该插件（不删文件，从工具箱移除），并记通知；
    ///   · 之前被禁用、但当前版本重新出现在已上架列表 → 解除禁用。
    /// 返回本次新增的通知。
    /// </summary>
    private static List<PluginRevocationNotice> ApplyRevocations(StoreIndexDoc doc)
    {
        var added = new List<PluginRevocationNotice>();
        try
        {
            var blocked = doc.blocked ?? new List<StoreBlockedEntry>();
            var revoked = doc.revoked ?? new List<StoreRevokedEntry>();
            var listed = doc.plugins ?? new List<StorePluginEntry>();

            foreach (var p in Installed())
            {
                if (p.IsSystem) continue;
                var st = ReadState(p.Dir);
                if (st == null) continue;

                var blk = blocked.FirstOrDefault(b => string.Equals(b.id, p.Id, StringComparison.OrdinalIgnoreCase));
                if (blk != null)
                {
                    string reason = string.IsNullOrWhiteSpace(blk.reason) ? "平台已下架该插件" : blk.reason.Trim();
                    var notice = new PluginRevocationNotice
                    {
                        Id = p.Id, Name = p.Name, Action = "removed", Version = p.Version,
                        Reason = reason, AtTicks = DateTime.UtcNow.Ticks,
                    };
                    if (Uninstall(p.Id))
                    {
                        added.Add(notice);
                        DiagTracer.Trace("Plugin", $"整插件下架，已自动卸载 {p.Id} v{p.Version}：{reason}");
                        continue;
                    }
                    // 卸载失败（文件被占用等）→ 退化为禁用
                    if (!st.Disabled)
                    {
                        st.Disabled = true; st.DisabledReason = reason; st.DisabledTicks = DateTime.UtcNow.Ticks;
                        WriteState(p.Dir, st);
                        notice.Action = "disabled";
                        added.Add(notice);
                    }
                    continue;
                }

                var rv = revoked.FirstOrDefault(r =>
                    string.Equals(r.id, p.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.version, p.Version, StringComparison.OrdinalIgnoreCase));
                if (rv != null)
                {
                    if (!st.Disabled)
                    {
                        st.Disabled = true;
                        st.DisabledReason = string.IsNullOrWhiteSpace(rv.reason) ? "平台已下架该版本" : rv.reason.Trim();
                        st.DisabledTicks = DateTime.UtcNow.Ticks;
                        WriteState(p.Dir, st);
                        added.Add(new PluginRevocationNotice
                        {
                            Id = p.Id, Name = p.Name, Action = "disabled", Version = p.Version,
                            Reason = st.DisabledReason, AtTicks = st.DisabledTicks,
                        });
                        DiagTracer.Trace("Plugin", $"版本被下架，已禁用 {p.Id} v{p.Version}：{st.DisabledReason}");
                    }
                    continue;
                }

                if (st.Disabled)
                {
                    var le = listed.FirstOrDefault(x => string.Equals(x.id, p.Id, StringComparison.OrdinalIgnoreCase));
                    if (le != null && CompareVersions(le.version, p.Version) >= 0)
                    {
                        st.Disabled = false; st.DisabledReason = ""; st.DisabledTicks = 0;
                        WriteState(p.Dir, st);
                        DiagTracer.Trace("Plugin", $"插件重新上架，已解除禁用 {p.Id} v{p.Version}");
                    }
                }
            }

            if (added.Count > 0)
            {
                var all = LoadNotices();
                all.AddRange(added);
                SaveNotices(all);
            }
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "处理撤回信息失败: " + ex.Message);
        }
        return added;
    }

    // ------------------------------------------------------------------ imagxhci 服务器下载 / 更新（旧路径保持）

    private sealed class ServerManifest
    {
        public string Version { get; set; } = "";
        public List<ServerFile> Files { get; set; } = new();
    }

    private sealed class ServerFile
    {
        public string Name { get; set; } = "";
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
    }

    private static string? BaseUrl
    {
        get
        {
            var b = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
            return b.Length == 0 ? null : b;
        }
    }

    private static async Task<ServerManifest?> FetchServerManifestAsync(string chip, CancellationToken ct)
    {
        var baseUrl = BaseUrl;
        if (baseUrl == null) return null;
        try
        {
            var url = $"{baseUrl}/dl/pwn/{Uri.EscapeDataString(chip)}/manifest.json";
            var json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            var m = JsonSerializer.Deserialize<ServerManifest>(json, JsonOpts);
            if (m?.Files == null || m.Files.Count == 0) return null;
            foreach (var need in ImagXhciFiles)
            {
                if (!m.Files.Exists(f => string.Equals(f.Name, need, StringComparison.OrdinalIgnoreCase)))
                    return null;
            }
            return m;
        }
        catch
        {
            return null;   // 离线 / 404 / 超时：调用方退回内置包
        }
    }

    private static string Sha256Hex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static async Task<bool> DownloadFromServerAsync(
        string chip, ServerManifest m, IProgress<string>? progress, CancellationToken ct)
    {
        var baseUrl = BaseUrl;
        if (baseUrl == null) return false;

        var dst = DirFor(ImagXhciId);
        var tmp = dst + ".tmp";
        try
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);

            foreach (var name in ImagXhciFiles)
            {
                ct.ThrowIfCancellationRequested();
                var f = m.Files.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (f == null) return false;

                progress?.Report("正在下载 " + name + "…");
                var url = $"{baseUrl}/dl/pwn/{Uri.EscapeDataString(chip)}/{Uri.EscapeDataString(f.Name)}";
                var bytes = await Http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
                if (f.Size > 0 && bytes.Length != f.Size) return false;
                if (!string.IsNullOrWhiteSpace(f.Sha256) &&
                    !string.Equals(Sha256Hex(bytes), f.Sha256, StringComparison.OrdinalIgnoreCase))
                    return false;
                await File.WriteAllBytesAsync(Path.Combine(tmp, name), bytes, ct).ConfigureAwait(false);
            }

            // 成功：写元数据再整体替换旧目录
            var meta = ReadBundledManifest() ?? ReadManifestFile(Path.Combine(dst, MetaFile))
                       ?? new PluginManifest { Id = ImagXhciId, Author = new() { Name = "iMag" } };
            meta.Id = ImagXhciId;
            meta.Name = string.IsNullOrWhiteSpace(meta.Name) ? ImagXhciId : meta.Name;
            meta.Version = m.Version ?? "";
            meta.Source = "服务器";
            meta.InstalledTicks = DateTime.UtcNow.Ticks;
            await File.WriteAllTextAsync(Path.Combine(tmp, MetaFile),
                JsonSerializer.Serialize(meta, PrettyOpts), Encoding.UTF8, ct).ConfigureAwait(false);

            if (Directory.Exists(dst)) Directory.Delete(dst, true);
            Directory.Move(tmp, dst);
            return true;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "服务器下载失败: " + ex.Message);
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
            return false;
        }
    }

    /// <summary>已安装时检查服务器版本；版本不同就静默更新（来源改为服务器）。返回是否更新了。</summary>
    public static async Task<bool> TryUpdateFromServerAsync(
        string chip, IProgress<string>? progress, CancellationToken ct = default)
    {
        var cur = GetInstalled(ImagXhciId);
        if (cur == null) return false;

        var m = await FetchServerManifestAsync(chip, ct).ConfigureAwait(false);
        if (m == null) return false;
        if (string.Equals(cur.Version, m.Version, StringComparison.OrdinalIgnoreCase)) return false;

        progress?.Report("正在更新 imagxhci…");
        return await DownloadFromServerAsync(chip, m, progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 确保 imagxhci 可用（PwnDFU 装驱动前调用）：
    ///   已安装 → 顺手尝试在线更新（失败不影响）；
    ///   未安装 → 先试服务器下载（卸载后「重新到 pwntool 下载」），离线则退回内置包。
    /// </summary>
    public static async Task<(bool Ok, string Message)> EnsureImagXhciAsync(
        string chip, IProgress<string>? progress, CancellationToken ct = default)
    {
        var cur = GetInstalled(ImagXhciId);
        if (cur != null)
        {
            try { await TryUpdateFromServerAsync(chip, progress, ct).ConfigureAwait(false); } catch { }
            return (true, "");
        }

        var m = await FetchServerManifestAsync(chip, ct).ConfigureAwait(false);
        if (m != null && await DownloadFromServerAsync(chip, m, progress, ct).ConfigureAwait(false))
            return (true, "");

        if (InstallFromBundle())
            return (true, "");

        return (false, "没有可用的 imagxhci 组件");
    }
}
