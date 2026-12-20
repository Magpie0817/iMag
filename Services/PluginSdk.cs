using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace iMag.Services;

/// <summary>
/// 插件页面标准控件套件（CSS + JS SDK）：编译进程序集（Resources：PluginSdk\imag-plugin.css / .js），
/// 由 PluginToolPage 在文档创建前自动注入，插件页面不需要手动引用。
/// 同时在 Tools\PluginTemplate\sdk\ 下放了同一份文件，方便开发者在本地浏览器里预览。
/// </summary>
public static class PluginSdk
{
    private const string CssResource = "iMag.PluginSdk.imag-plugin.css";
    private const string JsResource = "iMag.PluginSdk.imag-plugin.js";

    private static string? _css;
    private static string? _js;

    public static string Css => _css ??= Load(CssResource, FallbackCss);
    public static string Js => _js ??= Load(JsResource, FallbackJs);

    private static string Load(string name, string fallback)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var s = asm.GetManifestResourceStream(name);
            if (s == null) return fallback;
            using var r = new StreamReader(s, Encoding.UTF8);
            var text = r.ReadToEnd();
            return string.IsNullOrWhiteSpace(text) ? fallback : text;
        }
        catch
        {
            return fallback;
        }
    }

    // 资源缺失时的兜底（理论上不会走到；保证页面至少不裸奔）
    private const string FallbackCss =
        "body{font-family:'Segoe UI','Microsoft YaHei UI',sans-serif;margin:20px;color:#1b1b1f;background:#f6f6f8}" +
        "@media(prefers-color-scheme:dark){body{color:#f2f2f5;background:#202024}}";

    private const string FallbackJs =
        "(function(){window.imag=window.imag||{getContext:function(){return Promise.reject(new Error('SDK 未加载'))}," +
        "run:function(){return Promise.reject(new Error('SDK 未加载'))},onDeviceChange:function(){},ui:{}}})();";
}
