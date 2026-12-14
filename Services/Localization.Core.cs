using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace iMag.Services;

/// <summary>一种可用语言（对应 Strings 目录下的一个 JSON 文件）。</summary>
public sealed class LangOption
{
    /// <summary>语言代码，就是文件名去掉 .json，例如 zh-CN。</summary>
    public string Code { get; init; } = "";

    /// <summary>用该语言自己写的显示名（取文件里的 _meta.name）。</summary>
    public string Name { get; init; } = "";

    /// <summary>实际读到的文件路径；为空表示只有代码内置兜底，没有资源文件。</summary>
    public string FilePath { get; init; } = "";

    /// <summary>这个文件里有多少条文案（不含 _meta）。</summary>
    public int KeyCount { get; init; }

    public bool HasFile => FilePath.Length > 0;
}

/// <summary>
/// 语言资源的装载与查询。
///
/// 刻意不碰 WinRT、设置与界面：这一层能被自检工程直接编进去跑，
/// 「文件缺失 / JSON 坏掉 / 缺键 → 回落简体中文」是可验证的事实，不是靠读代码猜。
/// 系统语言列表与目录位置由外面的 <see cref="L"/> 提供。
///
/// 取文案三层：
///   ① 当前语言文件里的键；
///   ② zh-CN（基准语言）文件里的同名键；
///   ③ 调用处内联的中文（最后一道，保证界面不会露出英文字母键名）。
/// </summary>
public sealed class LangCatalog
{
    /// <summary>跟随系统（设置里存的字面值）。</summary>
    public const string Auto = "auto";

    /// <summary>基准语言：任何异常与缺失都落到它身上。</summary>
    public const string Chinese = "zh-CN";

    public const string English = "en-US";

    /// <summary>代码里有内联文案的内置语言：文件缺失也列在设置里。</summary>
    private static readonly string[] BuiltIn = { Chinese, English };

    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _fallback = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<LangOption> _available = new();

    private Dictionary<string, string> _current = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>实际生效的语言。请求的语言文件读不到时是 zh-CN。</summary>
    public string Current { get; private set; } = Chinese;

    /// <summary>请求的语言没读成，界面正文实际是中文。设置页据此给一句说明。</summary>
    public bool UsingFallback { get; private set; }

    public bool IsEnglish => Current.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    /// <summary>所有可用语言（简体中文永远排第一）。</summary>
    public IReadOnlyList<LangOption> Available => _available;

    public int CurrentKeyCount => _current.Count;

    public int FallbackKeyCount => _fallback.Count;

    /// <summary>
    /// 装载。参数都可以为空：空目录 = 只剩内联兜底，不会抛异常。
    /// </summary>
    /// <param name="roots">语言文件所在目录，按顺序扫，后扫的覆盖先扫的（用户目录盖过安装目录）。</param>
    /// <param name="preference">auto 或具体语言代码。</param>
    /// <param name="systemLanguages">系统语言列表，preference 为 auto 时用它挑。</param>
    public void Load(IEnumerable<string>? roots, string? preference, IReadOnlyList<string>? systemLanguages)
    {
        Discover(roots);

        // 基准语言先装：它是一切异常的归宿
        _fallback.Clear();
        LoadInto(Chinese, _fallback);

        string want = Resolve(preference, systemLanguages);
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        bool sameAsBase = string.Equals(want, Chinese, StringComparison.OrdinalIgnoreCase);
        if (!sameAsBase) LoadInto(want, dict);

        if (sameAsBase || dict.Count == 0)
        {
            // 当前语言的文件不在、读坏、或者一条键都没有：整段用中文
            UsingFallback = !sameAsBase;
            Current = Chinese;
            _current = new Dictionary<string, string>(_fallback, StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            UsingFallback = false;
            Current = want;
            _current = dict;
        }

        DiagTracer.Trace("语言", Describe());
    }

    /// <summary>
    /// 取一条文案：当前语言 → 简体中文 → 返回 key（或调用方给的内联中文）。
    /// </summary>
    /// <param name="zh">内联兜底中文；给了它就不会返回裸 key。</param>
    /// <param name="en">两个资源文件都缺这条键时，英文环境用这个。</param>
    public string Get(string key, string? zh = null, string? en = null)
    {
        if (string.IsNullOrEmpty(key)) return zh ?? "";

        if (_current.TryGetValue(key, out var s) && !string.IsNullOrEmpty(s)) return s;
        if (_fallback.TryGetValue(key, out var f) && !string.IsNullOrEmpty(f)) return f;

        if (zh == null) return key;
        return IsEnglish && !string.IsNullOrEmpty(en) ? en! : zh;
    }

    /// <summary>语言代码的显示名：优先用语言文件里的 _meta.name。</summary>
    public string NameOf(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return BuiltInName(Chinese);

        var hit = _available.FirstOrDefault(o => string.Equals(o.Code, code, StringComparison.OrdinalIgnoreCase));
        return hit?.Name ?? BuiltInName(code!.Trim());
    }

    /// <summary>把设置值（auto / 具体语言代码）解析成实际语言。</summary>
    public string Resolve(string? preference, IReadOnlyList<string>? systemLanguages)
    {
        string pref = (preference ?? "").Trim();

        // 显式选了某种语言：文件存在就用它（缺键再逐条回落中文），不存在整体回落中文
        if (pref.Length > 0 && !string.Equals(pref, Auto, StringComparison.OrdinalIgnoreCase))
            return MatchCode(pref) ?? Chinese;

        // 跟随系统：按系统语言列表逐个匹配（Windows 会给 zh-Hans-CN 这类带脚本的标签）
        if (systemLanguages != null)
        {
            foreach (string lang in systemLanguages)
            {
                string? hit = MatchCode(lang);
                if (hit != null) return hit;
            }
        }

        return Chinese;
    }

    /// <summary>一行状态，给日志与设置页用。</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        sb.Append("生效 ").Append(Current).Append('（').Append(NameOf(Current)).Append('）');
        if (UsingFallback) sb.Append("，语言文件缺失，已回落简体中文");
        sb.Append("，键 ").Append(_current.Count).Append('/').Append(_fallback.Count);
        sb.Append("，可用 ").Append(string.Join("、", _available.Select(o => o.Code)));
        return sb.ToString();
    }

    // ------------------------------------------------------------------ 旗帜

    /// <summary>
    /// 语言对应的旗帜图（Assets\Flags\{返回}.png，没有就返回空串）。
    /// 先走显式规则（中文各变体、台湾地区用中国国旗等），
    /// 其余语言按「语言代码里的地区段小写」找图：ja-JP → jp、ko-KR → kr、es-ES → es。
    /// 也就是说以后加一门语言，只要丢一张 {地区}.png 进 Assets\Flags 即可，不用改这里。
    /// </summary>
    public static string FlagOf(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        string c = code!.Trim().ToLowerInvariant();

        string? explicitMap = c switch
        {
            "zh-cn" or "zh-hans" => "cn",
            "en-us" => "us",
            "en-gb" => "gb",
            "zh-tw" or "zh-hant" => "cn",   // 中国台湾地区：中国国旗 + TW 角标
            "zh-hk" => "hk",
            "zh-mo" => "mo",
            _ => null,
        };
        if (explicitMap != null) return explicitMap;

        // 通用规则：ja-JP → jp、ko-KR → kr、es-ES → es、de-DE → de …
        string[] parts = c.Split('-', '_');
        string region = parts.Length >= 2 ? parts[^1] : parts[0];
        return region.Length == 2 ? region : "";
    }

    /// <summary>旗帜右下角的角标（例如台湾地区的 TW）。没有角标返回空串。</summary>
    public static string FlagBadge(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        return code!.Trim().ToLowerInvariant() switch
        {
            "zh-tw" => "TW",
            "zh-hant" => "TW",
            _ => "",
        };
    }

    // ------------------------------------------------------------------ 内部

    /// <summary>把一个语言标签匹配到已有的语言代码；匹配不到返回 null。</summary>
    private string? MatchCode(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        string t = tag!.Trim();

        // ① 完全一致
        var exact = _available.FirstOrDefault(o => string.Equals(o.Code, t, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact.Code;

        // ② 主语言 + 地区：zh-Hans-CN → zh-CN、en-US-x-foo → en-US
        string[] parts = t.Split('-', '_');
        if (parts.Length >= 2)
        {
            string lang = parts[0];
            string region = parts[^1];
            if (region.Length is 2 or 3)
            {
                string guess = lang + "-" + region.ToUpperInvariant();
                var byRegion = _available.FirstOrDefault(o => string.Equals(o.Code, guess, StringComparison.OrdinalIgnoreCase));
                if (byRegion != null) return byRegion.Code;
            }
        }

        // ③ 只按主语言取第一个（en-GB 没有专门文件时先用 en-US）
        var byLang = _available.FirstOrDefault(o =>
            string.Equals(o.Code, parts[0], StringComparison.OrdinalIgnoreCase) ||
            o.Code.StartsWith(parts[0] + "-", StringComparison.OrdinalIgnoreCase));
        return byLang?.Code;
    }

    private void Discover(IEnumerable<string>? roots)
    {
        _files.Clear();
        _available.Clear();

        if (roots != null)
        {
            foreach (string root in roots)
            {
                try
                {
                    if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                    foreach (string file in Directory.GetFiles(root, "*.json"))
                    {
                        string code = Path.GetFileNameWithoutExtension(file);
                        if (code.Length == 0 || code[0] == '_') continue;   // _template.json 之类不当作语言
                        _files[code] = file;                                // 后扫的覆盖先扫的
                    }
                }
                catch { }
            }
        }

        var list = new List<LangOption>();
        foreach (var kv in _files)
        {
            var (name, count) = ReadMeta(kv.Value);
            list.Add(new LangOption
            {
                Code = kv.Key,
                Name = string.IsNullOrWhiteSpace(name) ? BuiltInName(kv.Key) : name!,
                FilePath = kv.Value,
                KeyCount = count,
            });
        }

        // 内置语言即使文件缺失也要列出来：调用处的内联文案还能兜底
        foreach (string code in BuiltIn)
        {
            if (list.Any(o => string.Equals(o.Code, code, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(new LangOption { Code = code, Name = BuiltInName(code), FilePath = "", KeyCount = 0 });
        }

        // 简体中文永远排第一，其余按代码排序
        list.Sort((a, b) =>
        {
            bool ca = string.Equals(a.Code, Chinese, StringComparison.OrdinalIgnoreCase);
            bool cb = string.Equals(b.Code, Chinese, StringComparison.OrdinalIgnoreCase);
            if (ca != cb) return ca ? -1 : 1;
            return string.Compare(a.Code, b.Code, StringComparison.OrdinalIgnoreCase);
        });

        _available.AddRange(list);
    }

    /// <summary>把一个语言文件的文案填进字典；读不到或解析失败时字典保持为空。</summary>
    private bool LoadInto(string code, Dictionary<string, string> target)
    {
        if (!_files.TryGetValue(code, out string? path)) return false;
        return ReadStrings(path, target);
    }

    /// <summary>读一个 JSON 文件的文案（_ 开头的字段跳过）。</summary>
    private static bool ReadStrings(string path, Dictionary<string, string> target)
    {
        try
        {
            string text = File.ReadAllText(path, Encoding.UTF8);
            using var doc = JsonDocument.Parse(text, Options);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.Length == 0 || prop.Name[0] == '_') continue;      // _meta 等说明字段
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                string? v = prop.Value.GetString();
                if (!string.IsNullOrEmpty(v)) target[prop.Name] = v!;
            }

            return target.Count > 0;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("语言", $"读取 {Path.GetFileName(path)} 失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>读 _meta.name（只扫文件头部，不整份解析 —— Discover 在启动关键路径上）。</summary>
    private static (string? Name, int Count) ReadMeta(string path)
    {
        try
        {
            // _meta 永远是合并脚本写出的第一个字段，name 一定落在文件最前面几 KB；
            // 20 个语言文件如果全量解析，启动要多花一两百毫秒。
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[8192];
            int n = fs.Read(buf, 0, buf.Length);
            string head = Encoding.UTF8.GetString(buf, 0, n);
            var m = Regex.Match(head, "\"name\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            string? name = m.Success ? Regex.Unescape(m.Groups[1].Value) : null;
            return (name, 0);
        }
        catch { return (null, 0); }
    }

    /// <summary>手写维护的 JSON：允许注释与多余逗号，别因为一个逗号整份作废。</summary>
    private static readonly JsonDocumentOptions Options = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static string BuiltInName(string code) => code switch
    {
        "zh-CN" => "简体中文",
        "zh-TW" => "繁體中文",
        "zh-HK" => "繁體中文（中國香港）",
        "en-US" => "English",
        "en-GB" => "English (UK)",
        "ja-JP" => "日本語",
        "ko-KR" => "한국어",
        "de-DE" => "Deutsch",
        "fr-FR" => "Français",
        "es-ES" => "Español",
        "pt-BR" => "Português (Brasil)",
        "ru-RU" => "Русский",
        _ => code,
    };
}
