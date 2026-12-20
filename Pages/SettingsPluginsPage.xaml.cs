using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 设置 → 插件：
///   · 已安装：名称、来源、作者、版本、签名/禁用状态、工具箱工具，支持卸载与举报；
///   · 插件市场：搜索 / 分类浏览平台上的第三方插件，查看详情（说明、版本历史、签名校验状态）并安装、更新、举报；
///   · 顶部撤回通知条：平台下架/封禁插件后，客户端同步时自动卸载或禁用，并在这里提示。
///   · 「安装本地插件…」用于开发者调试，需要在 设置 → 隐私 打开「允许安装未签名插件」。
/// imagxhci 仍随包内置、联网自动更新；第三方插件按 plugin.json schema 2 通用加载。
/// </summary>
public sealed partial class SettingsPluginsPage : Page
{
    private bool _busy;
    private bool _localHooked;
    private string _tab = "installed";
    private bool _marketLoaded;
    private bool _marketLoading;
    private List<StorePluginEntry> _market = new();

    public SettingsPluginsPage()
    {
        this.InitializeComponent();
        this.Loaded += (_, _) =>
        {
            AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
            AttachLocalInstall();
            InitCategoryBox();
            SwitchTab(_tab);
            Reload();
            UpdateNotices();
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = CheckUpdateAsync();
    }

    /// <summary>XAML 新加的按钮用 FindName 挂钩（旧 obj 的 g.i.cs 里还没有这个字段）。</summary>
    private void AttachLocalInstall()
    {
        if (FindName("InstallLocalBtn") is Button b && !_localHooked)
        {
            _localHooked = true;
            b.Click += InstallLocal_Click;
        }
    }

    private static Brush ThemeBrush(string key)
    {
        try { return (Brush)Application.Current.Resources[key]; }
        catch { return new SolidColorBrush(Microsoft.UI.Colors.Gray); }
    }

    private static string SourceText(string source) => string.IsNullOrWhiteSpace(source) ? "—" : source;

    private static string CategoryLabel(string? cat) => (cat ?? "").Trim().ToLowerInvariant() switch
    {
        "tool" => "工具",
        "device" => "设备",
        "backup" => "备份",
        "firmware" => "固件",
        "other" or "" => "其他",
        _ => cat ?? "",
    };

    private void InitCategoryBox()
    {
        if (MarketCategoryBox == null || MarketCategoryBox.Items.Count > 0) return;
        MarketCategoryBox.Items.Add(new ComboBoxItem { Content = "全部分类", Tag = "all" });
        MarketCategoryBox.Items.Add(new ComboBoxItem { Content = "工具", Tag = "tool" });
        MarketCategoryBox.Items.Add(new ComboBoxItem { Content = "设备", Tag = "device" });
        MarketCategoryBox.Items.Add(new ComboBoxItem { Content = "备份", Tag = "backup" });
        MarketCategoryBox.Items.Add(new ComboBoxItem { Content = "固件", Tag = "firmware" });
        MarketCategoryBox.Items.Add(new ComboBoxItem { Content = "其他", Tag = "other" });
        MarketCategoryBox.SelectedIndex = 0;
    }

    // ------------------------------------------------------------------ 标签切换

    private void SwitchTab(string tab)
    {
        _tab = tab == "market" ? "market" : "installed";
        if (InstalledPanel != null)
            InstalledPanel.Visibility = _tab == "installed" ? Visibility.Visible : Visibility.Collapsed;
        if (MarketPanel != null)
            MarketPanel.Visibility = _tab == "market" ? Visibility.Visible : Visibility.Collapsed;
        ApplyTabStyle(TabInstalledBtn, _tab == "installed");
        ApplyTabStyle(TabMarketBtn, _tab == "market");
        if (_tab == "market" && !_marketLoaded && !_marketLoading)
            _ = LoadMarketAsync();
    }

    private static void ApplyTabStyle(Button? b, bool active)
    {
        if (b == null) return;
        try
        {
            b.Style = active ? Application.Current.Resources["AccentButtonStyle"] as Style : null;
        }
        catch { }
    }

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag) SwitchTab(tag);
    }

    // ------------------------------------------------------------------ 已安装列表

    private void Reload()
    {
        if (PluginList == null) return;
        PluginList.Children.Clear();
        var list = PluginManager.Installed();
        if (EmptyPanel != null)
            EmptyPanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (list.Count == 0)
            StatusText.Text = "";
        else if (string.IsNullOrEmpty(StatusText.Text))
            StatusText.Text = $"已安装 {list.Count} 个插件";
        foreach (var p in list) PluginList.Children.Add(BuildCard(p));
    }

    private FrameworkElement BuildCard(PluginInfo p)
    {
        var info = new StackPanel { Spacing = 4 };

        info.Children.Add(new TextBlock
        {
            Text = p.Name,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });

        info.Children.Add(new TextBlock
        {
            Text = $"来源：{SourceText(p.Source)}    作者：{SourceText(p.Author)}    版本：{SourceText(p.Version)}",
            FontSize = 12,
            Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        // 状态：被平台下架禁用 / 未签名 / 平台已签名
        if (p.Disabled)
        {
            info.Children.Add(new TextBlock
            {
                Text = "已被平台下架并禁用" + (string.IsNullOrWhiteSpace(p.DisabledReason) ? "（不可运行，可卸载）" : "：" + p.DisabledReason),
                FontSize = 12,
                Foreground = ThemeBrush("SystemFillColorCriticalBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else if (!p.IsSystem && !p.Signed)
        {
            info.Children.Add(new TextBlock
            {
                Text = p.CanRun
                    ? "未签名（已在 设置 → 隐私 开启「允许安装未签名插件」，当前可运行）"
                    : "未签名 · 已禁用：需在 设置 → 隐私 开启「允许安装未签名插件」后才能运行",
                FontSize = 12,
                Foreground = ThemeBrush("SystemFillColorCautionBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else if (!p.IsSystem)
        {
            info.Children.Add(new TextBlock
            {
                Text = "平台签名有效",
                FontSize = 12,
                Foreground = ThemeBrush("SystemFillColorSuccessBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (p.HasTool)
        {
            info.Children.Add(new TextBlock
            {
                Text = $"工具箱工具：{p.ToolTitle}" + (p.ShowInToolbox ? "" : "（不在工具箱显示）"),
                FontSize = 12,
                Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (!string.IsNullOrWhiteSpace(p.Description))
        {
            info.Children.Add(new TextBlock
            {
                Text = p.Description,
                FontSize = 12,
                Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        info.Children.Add(new TextBlock
        {
            Text = $"大小 {p.SizeBytes / 1024.0:0} KB · 安装于 {p.InstalledAt:yyyy-MM-dd HH:mm}",
            FontSize = 11,
            Foreground = ThemeBrush("TextFillColorTertiaryBrush"),
        });

        var buttons = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

        if (!p.IsSystem)
        {
            var report = new Button { Content = "举报", Tag = p };
            report.Click += (_, _) => { if (report.Tag is PluginInfo pi) _ = ReportAsync(pi.Id, pi.Version, pi.Name); };
            buttons.Children.Add(report);
        }

        var uninstall = new Button
        {
            Content = "卸载",
            Tag = p.Id,
        };
        uninstall.Click += Uninstall_Click;
        buttons.Children.Add(uninstall);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(info, 0);
        grid.Children.Add(info);
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(buttons);

        return new Border
        {
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(8),
            Background = ThemeBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = grid,
        };
    }

    // ------------------------------------------------------------------ 撤回通知条

    private void UpdateNotices()
    {
        if (NoticeBanner == null || NoticeText == null) return;
        var list = PluginManager.LoadNotices();
        if (list.Count == 0)
        {
            NoticeBanner.Visibility = Visibility.Collapsed;
            NoticeText.Text = "";
            return;
        }
        var sb = new StringBuilder();
        foreach (var n in list)
        {
            if (sb.Length > 0) sb.Append('\n');
            string what = n.Action == "removed" ? "已被平台下架并自动卸载" : "已被平台下架并禁用";
            sb.Append($"{n.Name}（{n.Id} v{n.Version}）{what}");
            if (!string.IsNullOrWhiteSpace(n.Reason)) sb.Append("：" + n.Reason);
        }
        NoticeText.Text = sb.ToString();
        NoticeBanner.Visibility = Visibility.Visible;
    }

    private void DismissNotices_Click(object sender, RoutedEventArgs e)
    {
        PluginManager.ClearNotices();
        UpdateNotices();
    }

    // ------------------------------------------------------------------ 插件市场

    private async Task LoadMarketAsync()
    {
        if (_marketLoading) return;
        _marketLoading = true;
        try
        {
            if (MarketStatusText != null) MarketStatusText.Text = "正在加载插件市场…";
            if (MarketList != null) MarketList.Children.Clear();
            string q = MarketSearchBox?.Text?.Trim() ?? "";
            string cat = "all";
            if (MarketCategoryBox?.SelectedItem is ComboBoxItem ci && ci.Tag is string t) cat = t;
            var (ok, msg, total, items) = await PluginManager.FetchMarketAsync(q, cat);
            _marketLoading = false;
            if (!ok)
            {
                if (MarketStatusText != null) MarketStatusText.Text = msg;
                return;
            }
            _marketLoaded = true;
            _market = items;
            if (MarketStatusText != null)
                MarketStatusText.Text = total > items.Count
                    ? $"共 {total} 个插件，显示前 {items.Count} 个"
                    : $"共 {total} 个插件";
            RenderMarket(items);
        }
        catch
        {
            _marketLoading = false;
            if (MarketStatusText != null) MarketStatusText.Text = "加载失败，请稍后重试";
        }
    }

    private void RenderMarket(List<StorePluginEntry> items)
    {
        if (MarketList == null) return;
        MarketList.Children.Clear();
        if (items.Count == 0)
        {
            MarketList.Children.Add(new TextBlock
            {
                Text = "没有找到匹配的插件。",
                FontSize = 12,
                Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
            });
            return;
        }
        foreach (var e in items) MarketList.Children.Add(BuildMarketCard(e));
    }

    private FrameworkElement BuildMarketCard(StorePluginEntry e)
    {
        bool signed = PluginManager.VerifyStoreSignature(e);
        var cur = PluginManager.GetInstalled(e.id);
        bool installed = cur != null;
        bool disabled = installed && cur!.Disabled;
        bool canUpdate = installed && PluginManager.CompareVersions(e.version, cur!.Version) > 0;

        var info = new StackPanel { Spacing = 4 };

        info.Children.Add(new TextBlock
        {
            Text = e.name,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });

        var meta = new StringBuilder();
        meta.Append('v').Append(e.version);
        if (!string.IsNullOrWhiteSpace(e.author)) meta.Append(" · 作者 ").Append(e.author);
        meta.Append(" · ").Append(CategoryLabel(e.category));
        meta.Append(" · ").Append(e.size / 1024.0 <= 0 ? "—" : $"{e.size / 1024.0:0} KB");
        if (e.downloads > 0) meta.Append(" · 下载 ").Append(e.downloads);
        info.Children.Add(new TextBlock
        {
            Text = meta.ToString(),
            FontSize = 12,
            Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        var desc = !string.IsNullOrWhiteSpace(e.summary) ? e.summary : e.description;
        if (!string.IsNullOrWhiteSpace(desc))
        {
            if (desc.Length > 200) desc = desc[..200] + "…";
            info.Children.Add(new TextBlock
            {
                Text = desc,
                FontSize = 12,
                Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var status = new StringBuilder();
        if (disabled) status.Append($"已禁用（已安装 v{cur!.Version}，平台已下架）");
        else if (canUpdate) status.Append($"已安装 v{cur!.Version}，可更新到 v{e.version}");
        else if (installed) status.Append($"已安装 v{cur!.Version}");
        if (status.Length > 0) status.Append(" · ");
        status.Append(signed ? "平台签名有效" : "未签名 / 签名无效");

        info.Children.Add(new TextBlock
        {
            Text = status.ToString(),
            FontSize = 11,
            Foreground = (signed ? ThemeBrush("TextFillColorTertiaryBrush") : ThemeBrush("SystemFillColorCautionBrush")),
            TextWrapping = TextWrapping.Wrap,
        });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

        var installBtn = new Button
        {
            Content = canUpdate ? "更新" : (disabled ? "重新安装" : (installed ? "已安装" : "安装")),
            IsEnabled = !installed || canUpdate || disabled,
            Tag = e,
        };
        installBtn.Click += (_, _) => { if (installBtn.Tag is StorePluginEntry se) _ = InstallMarketAsync(se); };
        buttons.Children.Add(installBtn);

        var detailBtn = new Button { Content = "详情", Tag = e };
        detailBtn.Click += (_, _) => { if (detailBtn.Tag is StorePluginEntry se) _ = ShowMarketDetailAsync(se); };
        buttons.Children.Add(detailBtn);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(info, 0);
        grid.Children.Add(info);
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(buttons);

        return new Border
        {
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(8),
            Background = ThemeBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = grid,
        };
    }

    private void MarketSearch_Click(object sender, RoutedEventArgs e)
    {
        _ = LoadMarketAsync();
    }

    private async Task InstallMarketAsync(StorePluginEntry e)
    {
        if (_busy) return;
        try
        {
            bool signed = PluginManager.VerifyStoreSignature(e);
            var cur = PluginManager.GetInstalled(e.id);
            bool updating = cur != null && PluginManager.CompareVersions(e.version, cur.Version) > 0;
            string sigText = signed
                ? "平台签名有效（平台已为该版本的包体与元数据签名）"
                : (AppSettings.Instance.AllowUnsignedPlugins
                    ? "未通过平台签名校验（你已在 设置 → 隐私 开启「允许安装未签名插件」）"
                    : "未通过平台签名校验（将被拒绝；如确需安装，请先到 设置 → 隐私 开启「允许安装未签名插件」）");
            var perms = e.permissions != null && e.permissions.Length > 0 ? string.Join("、", e.permissions) : "未声明";
            var text =
                $"名称：{e.name}  v{e.version}\n" +
                $"作者：{(string.IsNullOrWhiteSpace(e.author) ? "—" : e.author)}\n" +
                $"大小：{e.size / 1024.0:0} KB\n" +
                $"签名：{sigText}\n" +
                $"权限：{perms}\n\n" +
                "插件页面运行在独立的 WebView2 沙箱中，只能通过 window.imag 读取设备信息或调用清单声明的动作；动作由宿主另起进程执行，不会加载进 iMag 进程。\n" +
                (updating ? "确认更新？" : "确认安装？");
            if (!await ConfirmInstallAsync(updating ? "更新插件" : "安装插件", text)) return;

            _busy = true;
            StatusText.Text = $"正在{(updating ? "更新" : "安装")} {e.name}…";
            var (ok, msg) = await PluginManager.InstallStoreEntryAsync(e);
            ToolRegistry.RefreshPluginTools();
            StatusText.Text = ok ? msg : "安装失败：" + msg;
            if (ok)
            {
                Reload();
                if (_marketLoaded && _tab == "market")
                {
                    _marketLoaded = true;
                    RenderMarket(_market);
                }
            }
        }
        catch
        {
            StatusText.Text = "安装失败，请稍后重试";
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task ShowMarketDetailAsync(StorePluginEntry e)
    {
        if (_busy) return;
        try
        {
            var d = await PluginManager.FetchMarketDetailAsync(e.id) ?? e;
            var body = new StackPanel { Spacing = 8 };

            var meta = new StringBuilder();
            meta.Append('v').Append(d.version);
            if (!string.IsNullOrWhiteSpace(d.author)) meta.Append(" · 作者 ").Append(d.author);
            if (!string.IsNullOrWhiteSpace(d.category)) meta.Append(" · ").Append(CategoryLabel(d.category));
            meta.Append(" · ").Append($"{d.size / 1024.0:0} KB");
            if (d.downloads > 0) meta.Append(" · 下载 ").Append(d.downloads);
            if (!string.IsNullOrWhiteSpace(d.publishedAt)) meta.Append(" · ").Append(d.publishedAt);
            body.Children.Add(new TextBlock { Text = meta.ToString(), FontSize = 12, Foreground = ThemeBrush("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });

            bool sigOk = PluginManager.VerifyStoreSignature(d);
            body.Children.Add(new TextBlock
            {
                Text = sigOk ? "平台签名：有效" : "平台签名：未签名或校验未通过",
                FontSize = 12,
                Foreground = sigOk ? ThemeBrush("SystemFillColorSuccessBrush") : ThemeBrush("SystemFillColorCautionBrush"),
                TextWrapping = TextWrapping.Wrap,
            });

            var descText = !string.IsNullOrWhiteSpace(d.description) ? d.description : d.summary;
            if (!string.IsNullOrWhiteSpace(descText) && descText != d.summary)
                body.Children.Add(new TextBlock { Text = descText, FontSize = 13, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(d.summary) && d.summary != descText)
                body.Children.Add(new TextBlock { Text = d.summary, FontSize = 12, Foreground = ThemeBrush("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });

            if (d.permissions != null && d.permissions.Length > 0)
                body.Children.Add(new TextBlock { Text = "权限声明：" + string.Join("、", d.permissions), FontSize = 12, TextWrapping = TextWrapping.Wrap });

            if (!string.IsNullOrWhiteSpace(d.homepage))
                body.Children.Add(new TextBlock { Text = "主页：" + d.homepage, FontSize = 12, Foreground = ThemeBrush("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });

            if (!string.IsNullOrWhiteSpace(d.readme))
            {
                body.Children.Add(new TextBlock { Text = "说明文档", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) });
                body.Children.Add(new Border
                {
                    Padding = new Thickness(10),
                    CornerRadius = new CornerRadius(6),
                    Background = ThemeBrush("CardBackgroundFillColorSecondaryBrush"),
                    Child = new TextBlock { Text = d.readme, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                });
            }

            if (d.versions != null && d.versions.Count > 0)
            {
                body.Children.Add(new TextBlock { Text = "版本历史", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) });
                foreach (var v in d.versions.Take(10))
                {
                    var line = $"v{v.version} · {v.size / 1024.0:0} KB";
                    if (!string.IsNullOrWhiteSpace(v.publishedAt)) line += " · " + v.publishedAt;
                    body.Children.Add(new TextBlock { Text = line, FontSize = 12, Foreground = ThemeBrush("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
                    if (!string.IsNullOrWhiteSpace(v.changelog))
                        body.Children.Add(new TextBlock { Text = v.changelog, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 0, 2) });
                }
            }

            body.Children.Add(new TextBlock
            {
                Text = "sha256：" + d.sha256,
                FontSize = 11,
                Foreground = ThemeBrush("TextFillColorTertiaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Margin = new Thickness(0, 4, 0, 0),
            });

            var scroll = new ScrollViewer
            {
                MaxHeight = 460,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = body,
            };

            var cur = PluginManager.GetInstalled(d.id);
            bool canUpdate = cur != null && PluginManager.CompareVersions(d.version, cur.Version) > 0;
            bool canInstall = cur == null || cur.Disabled || canUpdate;
            var dialog = new AppDialogContent
            {
                XamlRoot = this.XamlRoot,
                Title = d.name,
                Content = scroll,
                PrimaryButtonText = canInstall ? (canUpdate ? "更新" : (cur?.Disabled == true ? "重新安装" : "安装")) : "",
                SecondaryButtonText = "举报",
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Close,
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary && canInstall)
                await InstallMarketAsync(d);
            else if (result == ContentDialogResult.Secondary)
                await ReportAsync(d.id, d.version, d.name);
        }
        catch { }
    }

    // ------------------------------------------------------------------ 举报

    private async Task ReportAsync(string id, string version, string name)
    {
        try
        {
            if (!AccountService.Instance.IsSignedIn)
            {
                await ShowMessageAsync("举报插件", "举报前请先在账号中心登录 iMag 账号。");
                return;
            }
            var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
            var reasonBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            var reasons = new (string Key, string Label)[]
            {
                ("malware", "恶意软件 / 窃取数据"),
                ("privacy", "隐私问题"),
                ("broken", "无法使用 / 严重故障"),
                ("misleading", "描述与功能不符"),
                ("other", "其他"),
            };
            foreach (var r in reasons) reasonBox.Items.Add(new ComboBoxItem { Content = r.Label, Tag = r.Key });
            reasonBox.SelectedIndex = 0;
            var detailBox = new TextBox
            {
                PlaceholderText = "补充说明（可选，最多 500 字）",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MaxLength = 500,
                Height = 96,
            };
            panel.Children.Add(new TextBlock { Text = $"举报 {name}（{id} v{version}）", FontSize = 13, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = "举报理由", FontSize = 12, Foreground = ThemeBrush("TextFillColorSecondaryBrush") });
            panel.Children.Add(reasonBox);
            panel.Children.Add(detailBox);

            var dialog = new AppDialogContent
            {
                XamlRoot = this.XamlRoot,
                Title = "举报插件",
                Content = panel,
                PrimaryButtonText = "提交举报",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            string reason = (reasonBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "other";
            var (ok, msg) = await PluginManager.ReportPluginAsync(id, version, reason, detailBox.Text ?? "");
            await ShowMessageAsync("举报插件", msg);
            if (ok) StatusText.Text = msg;
        }
        catch { }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        try
        {
            var dialog = new AppDialogContent
            {
                XamlRoot = this.XamlRoot,
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "确定",
                DefaultButton = ContentDialogButton.Close,
            };
            await dialog.ShowAsync();
        }
        catch { }
    }

    // ------------------------------------------------------------------ 更新检查

    private async Task CheckUpdateAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            bool updated = false;
            if (PluginManager.GetInstalled(PluginManager.ImagXhciId) != null)
                updated |= await PluginManager.TryUpdateFromServerAsync(PluginManager.DefaultChip, null);
            var n = await PluginManager.CheckStoreUpdatesAsync();
            bool changed = updated || n > 0;
            ToolRegistry.RefreshPluginTools();
            UpdateNotices();
            Reload();
            if (changed)
            {
                StatusText.Text = "已更新到最新版。";
                if (_marketLoaded)
                {
                    _marketLoaded = false;
                    if (_tab == "market") _ = LoadMarketAsync();
                }
            }
        }
        catch { }
        finally { _busy = false; }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";
        Reload();
        UpdateNotices();
        if (_tab == "market") _ = LoadMarketAsync();
        _ = CheckUpdateAsync();
    }

    // ------------------------------------------------------------------ 本地 zip 安装 / 卸载

    private async void InstallLocal_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".zip");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file == null) return;

            _busy = true;
            StatusText.Text = "正在安装 " + file.Name + "…";
            var (ok, msg) = await PluginManager.InstallFromZipAsync(file.Path, "本地安装");
            ToolRegistry.RefreshPluginTools();
            StatusText.Text = ok ? msg : "安装失败：" + msg;
            if (ok) Reload();
        }
        catch
        {
            StatusText.Text = "安装失败，请确认文件未被占用后重试。";
        }
        finally { _busy = false; }
    }

    private async Task<bool> ConfirmAsync(string title, string content)
    {
        try
        {
            var dialog = new AppDialogContent
            {
                XamlRoot = this.XamlRoot,
                Title = title,
                Content = content,
                PrimaryButtonText = "卸载",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch { return false; }
    }

    private async Task<bool> ConfirmInstallAsync(string title, string content)
    {
        try
        {
            var dialog = new AppDialogContent
            {
                XamlRoot = this.XamlRoot,
                Title = title,
                Content = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "安装",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch { return false; }
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id) return;
        var tip = string.Equals(id, PluginManager.ImagXhciId, StringComparison.OrdinalIgnoreCase)
            ? "确定卸载 imagxhci 吗？卸载后需要重新到工具箱的 PwnDFU 工具里下载。"
            : $"确定卸载 {id} 吗？卸载后其工具箱入口会一并移除。";
        if (!await ConfirmAsync("卸载插件", tip)) return;

        if (PluginManager.Uninstall(id))
        {
            ToolRegistry.RefreshPluginTools();
            StatusText.Text = "已卸载。";
        }
        else
        {
            StatusText.Text = "卸载失败，请关闭占用后重试。";
        }
        Reload();
        if (_marketLoaded && _tab == "market") RenderMarket(_market);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(SettingsHomePage));
    }
}
