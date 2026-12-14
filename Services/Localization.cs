using System;
using System.Collections.Generic;
using System.IO;
using Windows.Globalization;
using Windows.Storage;

namespace iMag.Services;

/// <summary>
/// 界面语言的唯一开关 + 文案取用入口。
///
/// 文案存在 <c>Strings\{语言代码}.json</c> 里，一种语言一个文件，加语言不用改代码：
/// 丢一个 <c>ja-JP.json</c> 进 Strings 目录，设置页就会自动多出「日本語」。
///
/// 装载与回落规则在 <see cref="LangCatalog"/>（不依赖 WinRT，可自检）；
/// 这里只负责三件事：找目录、读系统语言、把设置里的偏好传下去。
///
/// 取文案的顺序是三层，任何一层出问题都不会让界面空掉：
///   ① 当前语言的资源文件；
///   ② 简体中文的资源文件（zh-CN.json，基准语言）；
///   ③ 调用处内联的中文（<c>L.T(key, "中文", "English")</c> 的第二个参数）。
/// 所以就算 JSON 没打进包、解析失败、或者少了几条键，界面也只会显示中文，不会出现空白或英文字母键名。
///
/// 为什么不用 resw + x:Uid：本应用界面大多是代码搭建、用 FindName 取控件的，
/// 走 XAML 资源反而更绕；resw 还依赖 PRI 正确打包，一旦出问题界面会成片空白。
/// JSON 是普通 Content 文件，读失败可以直接 catch 掉回落中文。
///
/// 用法：
///   L.T("Data.Tab.Photos")                       // 推荐：只给 key，文案在 JSON 里
///   L.T("Data.Tab.Photos", "照片", "Photos")      // 兼容：JSON 缺键时用内联的
///   L.F("WhatsNew.VersionTag", "iMag {0} | …", "iMag {0} | …", Version)
/// </summary>
public static class L
{
    /// <summary>跟随系统（设置里存的字面值）。</summary>
    public const string Auto = LangCatalog.Auto;

    /// <summary>基准语言：所有缺失和异常都回落到它。</summary>
    public const string Chinese = LangCatalog.Chinese;

    public const string English = LangCatalog.English;

    /// <summary>基准语言，永远可用。</summary>
    public const string FallbackLanguage = LangCatalog.Chinese;

    private static readonly LangCatalog _catalog = new();
    private static bool _loaded;

    /// <summary>当前实际生效的语言。加载失败时是 <see cref="Chinese"/>。</summary>
    public static string Current => _catalog.Current;

    /// <summary>当前生效语言的显示名（用该语言自己写）。</summary>
    public static string CurrentName => _catalog.NameOf(_catalog.Current);

    /// <summary>选中的语言文件没读到，界面实际显示中文；设置页据此给一句说明。</summary>
    public static bool UsingFallback => _catalog.UsingFallback;

    public static bool IsEnglish => _catalog.IsEnglish;

    /// <summary>所有可用语言（第一个永远是简体中文）。</summary>
    public static IReadOnlyList<LangOption> Available
    {
        get { EnsureLoaded(); return _catalog.Available; }
    }

    /// <summary>启动时调一次。</summary>
    public static void Initialize()
    {
        string pref = Auto;
        try { pref = AppSettings.Instance.Language; } catch { }
        Reload(pref);
    }

    /// <summary>重新扫描语言目录并按偏好装载。设置页切换语言时可调用（界面仍需重开才会全变）。</summary>
    public static void Reload(string? preference)
    {
        try
        {
            _catalog.Load(LangRoots(), preference, SystemLanguages());
        }
        catch (Exception ex)
        {
            // 连目录都扫不动：_catalog 内是空表，取文案会一路走内联中文
            DiagTracer.Trace("语言", "装载失败，界面使用内联中文：" + ex.Message);
        }
        finally { _loaded = true; }
    }

    // ------------------------------------------------------------------ 取文案

    /// <summary>取一条文案：当前语言 → 简体中文 → key 本身。</summary>
    public static string T(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        EnsureLoaded();
        return _catalog.Get(key);
    }

    /// <summary>
    /// 取一条文案，带内联兜底：资源文件里都没有这条键时，
    /// 英文环境用 <paramref name="en"/>，其余用 <paramref name="zh"/>。
    /// </summary>
    public static string T(string key, string zh, string? en = null)
    {
        if (string.IsNullOrEmpty(key)) return zh;
        EnsureLoaded();
        return _catalog.Get(key, zh, en);
    }

    /// <summary>带占位符的文案（参数与 string.Format 一致，格式串本身来自资源文件）。</summary>
    public static string F(string key, string zh, string? en, params object[] args)
        => Format(T(key, zh, en), args);

    /// <summary>带占位符、只给 key 的文案。</summary>
    public static string F(string key, params object[] args) => Format(T(key), args);

    private static string Format(string format, object[] args)
    {
        if (args.Length == 0) return format;
        try { return string.Format(format, args); }
        catch { return format; }   // 占位符对不上就把原文给出去，绝不让界面崩
    }

    /// <summary>语言在设置里的显示名（用该语言自己写，用户才看得懂）。</summary>
    public static string DisplayName(string? preference)
    {
        if (string.IsNullOrWhiteSpace(preference) ||
            string.Equals(preference, Auto, StringComparison.OrdinalIgnoreCase))
            return T("Settings.Language.FollowSystem", "跟随系统", "Follow system");

        EnsureLoaded();
        return _catalog.NameOf(preference!.Trim());
    }

    /// <summary>一行状态，给开发者工具与日志用。</summary>
    public static string Describe()
    {
        EnsureLoaded();
        return _catalog.Describe();
    }

    // ------------------------------------------------------------------ 环境

    /// <summary>没走 Initialize 就取文案时（例如自检程序）自动装一次。</summary>
    private static void EnsureLoaded()
    {
        if (_loaded) return;
        Initialize();
    }

    /// <summary>
    /// 语言目录。两处都扫，后扫的覆盖先扫的：
    ///   ① 安装目录下的 Strings\（随包分发）；
    ///   ② 用户数据目录下的 Strings\（临时修翻译时不用重新打包）。
    /// </summary>
    private static IEnumerable<string> LangRoots()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "Strings");

        string? local = null;
        try { local = Path.Combine(ApplicationData.Current.LocalFolder.Path, "Strings"); }
        catch { }   // 未打包运行时没有 ApplicationData
        if (!string.IsNullOrEmpty(local)) yield return local!;
    }

    /// <summary>系统语言列表；拿不到就返回 null，由基准语言兜底。</summary>
    private static IReadOnlyList<string>? SystemLanguages()
    {
        try { return ApplicationLanguages.Languages; }
        catch { return null; }
    }
}
