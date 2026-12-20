using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Web.WebView2.Core;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 第三方插件工具页宿主（同时也是 MultiTaskManager 里所有「插件工具」的页面）：
///   · 用 WebView2 加载插件目录里的 index.html（虚拟域名 plugin.imag.local，禁止外跳）；
///   · 页面加载前自动注入标准控件套件（PluginSdk：imag-plugin.css + window.imag JS SDK）；
///   · 页面只能通过 window.imag 桥接拿数据 / 跑动作：getContext、onDeviceChange、run；
///   · 插件动作由 PluginProcessRunner 起子进程执行（exe/ps1/bat），不加载插件 dll 进宿主进程。
/// </summary>
public sealed partial class PluginToolPage : Page
{
    private const string VirtualHost = "plugin.imag.local";

    private WebView2? _web;
    private Border? _overlay;
    private ProgressRing? _ring;
    private TextBlock? _overlayText;
    private Button? _overlayButton;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _timer;

    private string _pluginId = "";
    private string? _udid;
    private string? _pluginDir;
    private string? _dataDir;
    private PluginManifest? _manifest;
    private string _lastDeviceJson = "\u0000";
    private bool _navDone;
    private bool _subscribed;

    public PluginToolPage()
    {
        this.InitializeComponent();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        var nav = e.Parameter as PluginToolNavigation;
        if (nav == null && MultiTaskManager.Current?.Tool is { PluginId: not null } cur)
        {
            nav = new PluginToolNavigation
            {
                PluginId = cur.PluginId,
                ToolId = cur.Id,
                Udid = MultiTaskManager.Current.Udid,
            };
        }
        if (nav == null || string.IsNullOrWhiteSpace(nav.PluginId))
        {
            BuildShell();
            ShowError("缺少插件参数，无法打开插件页面。");
            return;
        }

        _pluginId = nav.PluginId;
        _udid = nav.Udid;
        BuildShell();
        await InitAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        try
        {
            if (_subscribed)
            {
                App.SelectedDeviceChanged -= OnSelectedDeviceChanged;
                _subscribed = false;
            }
            if (_timer != null)
            {
                _timer.Stop();
                _timer.Tick -= OnTimerTick;
                _timer = null;
            }
            var core = _web?.CoreWebView2;
            if (core != null)
            {
                core.WebMessageReceived -= OnWebMessageReceived;
                core.NavigationStarting -= OnNavigationStarting;
                core.NavigationCompleted -= OnNavigationCompleted;
            }
        }
        catch { }
        base.OnNavigatedFrom(e);
    }

    // ------------------------------------------------------------------ 外壳 / 错误提示

    private void BuildShell()
    {
        Root.Children.Clear();
        Root.Background = null;

        // 注意：WebView2 保持 Visible（Collapsed 下初始化/导航可能不工作），由不透明遮罩盖住
        _web = new WebView2
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        Root.Children.Add(_web);

        _ring = new ProgressRing { IsActive = true, Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Center };
        _overlayText = new TextBlock
        {
            Text = "正在加载插件…",
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 460,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            FontSize = 13,
        };
        _overlayButton = new Button
        {
            Content = "前往下载 WebView2 运行时",
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        _overlayButton.Click += async (_, _) =>
        {
            try { await Windows.System.Launcher.LaunchUriAsync(new Uri("https://go.microsoft.com/fwlink/p/?LinkId=2124703")); }
            catch { }
        };

        var panel = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(_ring);
        panel.Children.Add(_overlayText);
        panel.Children.Add(_overlayButton);

        Brush overlayBg;
        try { overlayBg = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]; }
        catch { overlayBg = new SolidColorBrush(Microsoft.UI.Colors.Black); }
        _overlay = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = overlayBg,
            Child = panel,
        };
        Root.Children.Add(_overlay);
    }

    private void ShowError(string message, bool showWebViewDownload = false)
    {
        try
        {
            if (_overlay == null) return;
            _overlay.Visibility = Visibility.Visible;
            if (_ring != null) { _ring.IsActive = false; _ring.Visibility = Visibility.Collapsed; }
            if (_overlayText != null) _overlayText.Text = message;
            if (_overlayButton != null) _overlayButton.Visibility = showWebViewDownload ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { }
    }

    // ------------------------------------------------------------------ 初始化 WebView2

    private async Task InitAsync()
    {
        try
        {
            var info = PluginManager.GetInstalled(_pluginId);
            _manifest = PluginManager.GetManifest(_pluginId);
            if (info == null || _manifest == null)
            {
                ShowError("插件未安装，或 plugin.json 已损坏。");
                return;
            }
            if (info.Disabled)
            {
                ShowError("该插件已被平台下架并禁用" +
                          (string.IsNullOrWhiteSpace(info.DisabledReason) ? "。" : "：" + info.DisabledReason));
                return;
            }
            if (!info.IsVerified && !AppSettings.Instance.AllowUnsignedPlugins)
            {
                ShowError("该插件未通过平台签名校验。如确要使用，请先到 设置 → 隐私 开启「允许安装未签名插件」。");
                return;
            }
            if (!info.HasPage || string.IsNullOrWhiteSpace(info.PageEntry))
            {
                ShowError("该插件没有提供页面（page.entry 缺失）。");
                return;
            }
            _pluginDir = Path.GetFullPath(PluginManager.DirFor(_pluginId));
            var entry = info.PageEntry.Replace('\\', '/');
            var full = Path.GetFullPath(Path.Combine(_pluginDir, entry.Replace('/', Path.DirectorySeparatorChar)));
            var prefix = _pluginDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                ShowError("插件页面文件不存在或路径非法。");
                return;
            }
            _dataDir = PluginManager.PluginDataDir(_pluginId);

            if (_web == null) return;
            try
            {
                await _web.EnsureCoreWebView2Async();
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("Plugin", "WebView2 初始化失败: " + ex.Message);
                ShowError("需要 Microsoft Edge WebView2 运行时才能显示插件页面。请安装后重试。", showWebViewDownload: true);
                return;
            }
            var core = _web.CoreWebView2;
            if (core == null)
            {
                ShowError("WebView2 初始化失败。", showWebViewDownload: true);
                return;
            }

            var dev = Helpers.DeveloperAccess.Allowed;
            try
            {
                core.Settings.AreDevToolsEnabled = dev;
                core.Settings.AreDefaultContextMenusEnabled = dev;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = true;
                core.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Auto;
            }
            catch { }

            core.SetVirtualHostNameToFolderMapping(VirtualHost, _pluginDir, CoreWebView2HostResourceAccessKind.DenyCors);
            core.NavigationStarting += OnNavigationStarting;
            core.NavigationCompleted += OnNavigationCompleted;
            core.WebMessageReceived += OnWebMessageReceived;
            core.NewWindowRequested += (_, args) => { args.Handled = true; };
            core.ProcessFailed += (_, _) =>
            {
                DispatcherQueue.TryEnqueue(() => ShowError("插件页面进程异常退出，请返回后重新打开。"));
            };

            await core.AddScriptToExecuteOnDocumentCreatedAsync(BuildBootstrapScript());

            App.SelectedDeviceChanged += OnSelectedDeviceChanged;
            _subscribed = true;
            _lastDeviceJson = DeviceJson();
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(2);
            _timer.IsRepeating = true;
            _timer.Tick += OnTimerTick;
            _timer.Start();

            var url = "https://" + VirtualHost + "/" + string.Join("/",
                entry.Split('/').Select(Uri.EscapeDataString));
            core.Navigate(url);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "打开插件页失败: " + ex.Message);
            ShowError("打开插件页面失败：" + ex.Message);
        }
    }

    private static string BuildBootstrapScript()
    {
        // 样式：注入到 DOMContentLoaded；SDK：立即执行，定义 window.imag
        var cssJson = JsonSerializer.Serialize(PluginSdk.Css);
        var sb = new StringBuilder();
        sb.Append("(function(){var css=").Append(cssJson)
          .Append(";function add(){try{var s=document.createElement('style');s.setAttribute('data-imag-ui','1');")
          .Append("s.textContent=css;(document.head||document.documentElement).appendChild(s);}catch(e){}}")
          .Append("if(document.readyState==='loading'){document.addEventListener('DOMContentLoaded',add);}else{add();}})();\n");
        sb.Append(PluginSdk.Js);
        return sb.ToString();
    }

    // ------------------------------------------------------------------ 导航 / 页面事件

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        // 只允许插件自己的虚拟域名；外部跳转一律取消
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var u) ||
            !string.Equals(u.Host, VirtualHost, StringComparison.OrdinalIgnoreCase))
        {
            args.Cancel = true;
            DiagTracer.Trace("Plugin", "拦截插件页外跳: " + args.Uri);
        }
    }

    private void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        _navDone = true;
        try
        {
            if (!args.IsSuccess)
            {
                ShowError($"插件页面加载失败（{args.WebErrorStatus}）");
                return;
            }
            if (_overlay != null) _overlay.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    private void OnSelectedDeviceChanged()
    {
        DispatcherQueue.TryEnqueue(PushDeviceIfChanged);
    }

    private void OnTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        PushDeviceIfChanged();
    }

    private void PushDeviceIfChanged()
    {
        try
        {
            if (!_navDone) return;
            var json = DeviceJson();
            if (json == _lastDeviceJson) return;
            _lastDeviceJson = json;
            PostToPage(new
            {
                type = "event",
                name = "device",
                data = JsonSerializer.Deserialize<JsonElement>(json),
            });
        }
        catch { }
    }

    // ------------------------------------------------------------------ 桥接：window.imag

    private string DeviceJson()
    {
        var d = BuildDevice();
        return d == null ? "null" : JsonSerializer.Serialize(d);
    }

    private object? BuildDevice()
    {
        try
        {
            var main = App.MainWindow as MainWindow;
            var list = main?.Devices;
            if (list == null || list.Count == 0) return null;

            string? want = App.SelectedDeviceUdid ?? _udid;
            DeviceInfo? d = null;
            if (!string.IsNullOrWhiteSpace(want))
                d = list.FirstOrDefault(x => !x.IsRecovery && string.Equals(x.Udid, want, StringComparison.OrdinalIgnoreCase));
            d ??= list.FirstOrDefault(x => !x.IsRecovery && string.Equals(x.Udid, App.SelectedDeviceUdid, StringComparison.OrdinalIgnoreCase));
            if (d == null) return null;

            string model = "";
            try
            {
                if (!string.IsNullOrWhiteSpace(d.ProductType))
                {
                    var n = DeviceModelMap.Resolve(d.ProductType).Name;
                    model = string.IsNullOrWhiteSpace(n) || n == d.ProductType ? d.ProductType : n;
                }
            }
            catch { }

            return new
            {
                udid = d.Udid ?? "",
                name = d.DeviceName ?? "",
                productType = d.ProductType ?? "",
                model,
                iosVersion = d.ProductVersion ?? "",
                serial = d.SerialNumber ?? "",
                batteryPercent = d.BatteryLevel,
                connection = d.ConnectionText,
                isWireless = d.IsWireless,
            };
        }
        catch { return null; }
    }

    private object BuildContext()
    {
        return new
        {
            app = new { version = BuildVersion.Version },
            plugin = new
            {
                id = _pluginId,
                name = _manifest?.Name ?? "",
                version = _manifest?.Version ?? "",
                dir = _pluginDir ?? "",
                dataDir = _dataDir ?? "",
            },
            device = BuildDevice(),
        };
    }

    private async void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        string raw;
        try { raw = args.WebMessageAsJson; }
        catch { return; }
        JsonDocument doc;
        try { doc = JsonDocument.Parse(raw); }
        catch { return; }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("type", out var tp) || tp.ValueKind != JsonValueKind.String) return;
            if (tp.GetString() != "call") return;
            var id = root.TryGetProperty("id", out var ide) && ide.ValueKind == JsonValueKind.String ? ide.GetString() ?? "" : "";
            var method = root.TryGetProperty("method", out var me) && me.ValueKind == JsonValueKind.String ? me.GetString() ?? "" : "";
            var pars = root.TryGetProperty("params", out var pe) && pe.ValueKind == JsonValueKind.Object ? pe : default;

            try
            {
                object? result;
                switch (method)
                {
                    case "getContext":
                        result = BuildContext();
                        break;
                    case "run":
                        result = await HandleRunAsync(pars);
                        break;
                    default:
                        throw new InvalidOperationException("未知方法：" + method);
                }
                PostToPage(new { type = "response", id, ok = true, result });
            }
            catch (Exception ex)
            {
                PostToPage(new { type = "response", id, ok = false, error = ex.Message });
            }
        }
    }

    private async Task<object> HandleRunAsync(JsonElement pars)
    {
        if (_manifest == null || _pluginDir == null || _dataDir == null)
            throw new InvalidOperationException("插件未就绪");

        var actionId = "";
        if (pars.ValueKind == JsonValueKind.Object &&
            pars.TryGetProperty("actionId", out var ae) && ae.ValueKind == JsonValueKind.String)
            actionId = ae.GetString() ?? "";
        if (string.IsNullOrWhiteSpace(actionId)) throw new InvalidOperationException("缺少 actionId");

        var action = (_manifest.Actions ?? Array.Empty<PluginActionDef>())
            .FirstOrDefault(a => string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase));
        if (action == null) throw new InvalidOperationException("未声明的动作：" + actionId);

        var extra = new List<string>();
        if (pars.ValueKind == JsonValueKind.Object && pars.TryGetProperty("args", out var argsEl))
        {
            if (argsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in argsEl.EnumerateArray())
                {
                    extra.Add(item.ValueKind switch
                    {
                        JsonValueKind.String => item.GetString() ?? "",
                        JsonValueKind.Number => item.GetRawText(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        _ => item.GetRawText(),
                    });
                }
            }
            else if (argsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in argsEl.EnumerateObject())
                {
                    var val = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? ""
                        : prop.Value.GetRawText();
                    extra.Add("--" + prop.Name + "=" + val);
                }
            }
        }

        var res = await PluginProcessRunner.RunAsync(
            _pluginDir, action, _pluginId, _manifest.Version, extra, _dataDir, DeviceJson(),
            System.Threading.CancellationToken.None);

        return new
        {
            code = res.Code,
            stdout = res.Stdout,
            stderr = res.Stderr,
            timedOut = res.TimedOut,
            error = res.Error,
        };
    }

    private void PostToPage(object payload)
    {
        try
        {
            var json = JsonSerializer.Serialize(payload);
            DispatcherQueue.TryEnqueue(() =>
            {
                try { _web?.CoreWebView2?.PostWebMessageAsJson(json); } catch { }
            });
        }
        catch { }
    }
}
